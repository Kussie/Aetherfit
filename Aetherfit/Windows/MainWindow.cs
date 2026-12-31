using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Aetherfit.Services.Designs;
using Aetherfit.Services.Integrations;
using Aetherfit.Ui;
using Aetherfit.Utils;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Components;
using Dalamud.Interface.ImGuiFileDialog;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;

namespace Aetherfit.Windows;

public partial class MainWindow : Window, IDisposable
{
    private readonly Plugin plugin;

    private FolderNode root = new();
    // Resolves a variant's Guid back to its DesignLeaf (display name/path/color) for tree nesting and
    // gallery stacking - a variant's own folder path can differ from its parent's, so it isn't
    // reachable by walking root the normal way once excluded from the flat/tree design lists.
    private Dictionary<Guid, DesignLeaf> designLeafById = new();
    private int designsCount;
    private string? designsError;
    // Mutually exclusive - setting one to a non-null value clears the other, so the right-hand pane
    // always knows which detail view to draw. Implemented as properties over private backing fields
    // (rather than patching every one of the many existing "selectedDesign = ..." call sites across the
    // MainWindow partials) so old and new call sites alike get this for free.
    private Guid? selectedDesignField;
    private Guid? selectedDesign
    {
        get => selectedDesignField;
        set
        {
            selectedDesignField = value;
            if (value != null)
                selectedPersonaField = null;
        }
    }

    private Guid? selectedPersonaField;
    private Guid? selectedPersona
    {
        get => selectedPersonaField;
        set
        {
            selectedPersonaField = value;
            if (value != null)
                selectedDesignField = null;
        }
    }
    private Guid? viewerFollowedDesign;
    private DesignLeaf? hoveredDesignForTooltip;

    // Session-only: the Edit Mode tree groups designs by job association, by tag, or by source
    // instead of folder path. At most one grouping is active at a time.
    private bool groupByJob;
    private bool groupByTags;
    private bool groupBySource;

    // Cover Mode's own grouping - independent of Edit Mode's groupBy* above, and persisted via
    // Configuration.GalleryGroupBy (see MainWindow.GalleryMode.cs) instead of a session-only field.
    // When on, variants show as their own flat cells instead of stacked behind their parent's.
    private bool coverUnstackVariants;

    // When a filter is active we force every matching tree node open and keep note of the previous state so it can be restored whe nthe filters are cleared
    private readonly Dictionary<uint, bool> treeOpenSnapshot = new();
    private bool wasFilterActive;
    // Set for the single frame after the filter changes. Pops matching nodes open to show results, but
    // otherwise stays out of the way so folders can still be collapsed.
    private bool expandTreesForFilter;
    // One-shot, consumed by ForceOpenIfFiltering the same frame they're set - the "Expand All"/"Collapse
    // All" tree buttons.
    private bool expandAllFoldersRequested;
    private bool collapseAllFoldersRequested;

    private Guid? revealDesignInTree;
    private List<string>? revealDesignFolderPath;
    // Set when the reveal target is itself a variant - DrawTree needs to force this (its parent's)
    // leaf row open too, in addition to opening ancestor folders.
    private Guid? revealDesignVariantParent;
    private FilterSnapshot filterSnapshot;
    private Dictionary<string, bool> filterTagsSnapshot = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<uint, bool> filterJobsSnapshot = new();
    private HashSet<EquipmentSlot> filterEquipmentSlotsSnapshot = new();

    private readonly FileDialogManager fileDialog = new();
    private const string ImageFilters = "Image{.png,.jpg,.jpeg,.webp}";

    // Applied at the top of the next Draw rather than immediately: on a fresh session OnOpen resets
    // the view mode, and this has to win over that.
    private Guid? pendingRevealDesign;

    // Starts false so OnOpen's view-mode reset below only ever fires once per plugin session - after
    // that, closing and reopening the window keeps whatever view the user left it on.
    private bool hasOpenedThisSession;

    private float leftPaneWidth = 260f;
    private const float MinLeftPaneWidth = 260f;

    private const string ApplyByTagPopupId = "ApplyRandomByTag";
    private List<string> availableTagsForPopup = new();
    private readonly HashSet<string> selectedTagsForApply = new(StringComparer.OrdinalIgnoreCase);

    public MainWindow(Plugin plugin)
        : base($"Aetherfit - {Plugin.Version}###AetherfitMain", ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse)
    {
        SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new Vector2(620, 400),
            MaximumSize = new Vector2(float.MaxValue, float.MaxValue)
        };

        this.plugin = plugin;
        Plugin.Framework.Update += OnFrameworkUpdate;
    }

    public void Dispose()
    {
        Plugin.Framework.Update -= OnFrameworkUpdate;
    }

    public override void OnOpen()
    {
        if (!hasOpenedThisSession)
        {
            hasOpenedThisSession = true;
            coverMode = plugin.Configuration.DefaultToCoverMode;
            groupByJob = false;
            groupByTags = false;
            groupBySource = false;
            coverUnstackVariants = false;
        }

        RefreshDesigns();
    }

    public void OpenDesign(Guid id)
    {
        // A design from a currently-disabled source can still be lingering in CachedOutfits for a
        // moment (e.g. a Health Report row clicked right after toggling the source off, before the
        // next refresh purges it) - refuse to open it rather than briefly showing something the user
        // just asked to hide.
        if (plugin.Configuration.CachedOutfits.TryGetValue(id, out var outfit)
            && !plugin.Configuration.IsProviderEnabled(outfit.Source))
            return;

        pendingRevealDesign = id;
        IsOpen = true;
    }

    // Switches to the plain folder tree (out of Cover Mode and out of any grouped-by view, since the
    // reveal path below only knows how to walk the plain FolderNode tree) and queues a one-shot
    // request that DrawTree picks up to force every ancestor folder open and scroll to the leaf.
    private void RevealDesignInTree(Guid id)
    {
        coverMode = false;
        groupByJob = false;
        groupByTags = false;
        groupBySource = false;

        // A variant isn't its own entry in FolderNode.Designs (it's nested under its parent's row
        // instead) - search for the parent, and remember to also force the parent's row open.
        var variant = plugin.Configuration.GetVariantInfo(id);
        var searchId = variant?.ParentId ?? id;

        var path = FindDesignFolderPath(root, searchId, new List<string>());
        if (path == null)
            return; // not present in the tree right now (e.g. filtered out)

        revealDesignInTree = id;
        revealDesignFolderPath = path;
        revealDesignVariantParent = variant != null ? searchId : null;
    }

    private static List<string>? FindDesignFolderPath(FolderNode node, Guid id, List<string> pathSoFar)
    {
        if (node.Designs.Any(d => d.Id == id))
            return new List<string>(pathSoFar);

        foreach (var (name, folder) in node.Folders)
        {
            pathSoFar.Add(name);
            var found = FindDesignFolderPath(folder, id, pathSoFar);
            if (found != null)
                return found;
            pathSoFar.RemoveAt(pathSoFar.Count - 1);
        }
        return null;
    }

    public override void Draw()
    {
        if (pendingRevealDesign is { } reveal)
        {
            selectedDesign = reveal;
            coverMode = false;
            pendingRevealDesign = null;
        }

        var style = ImGui.GetStyle();

        DrawTopToolbar();
        ImGui.Separator();

        var bottomRowHeight = ImGui.GetFrameHeight() + style.ItemSpacing.Y;
        var bodyHeight = Math.Max(0, ImGui.GetContentRegionAvail().Y - bottomRowHeight - style.ItemSpacing.Y);

        if (coverMode)
        {
            using (var full = ImRaii.Child("CoverModePane", new Vector2(0, bodyHeight), true))
            {
                if (full.Success)
                    DrawCoverModePane();
            }
        }
        else
        {
            var scale = ImGuiHelpers.GlobalScale;
            // Wide enough to hover without pixel-hunting; the visible line stays centred in it.
            var splitterW = 10f * scale;
            var maxLeft = Math.Max(MinLeftPaneWidth, Math.Min(460f, (ImGui.GetWindowSize().X / scale) - 200f));
            var actualLeftW = Math.Clamp(leftPaneWidth, MinLeftPaneWidth, maxLeft) * scale;

            using (var left = ImRaii.Child("OutfitTree", new Vector2(actualLeftW, bodyHeight), true))
            {
                if (left.Success)
                    DrawLeftPane();
            }

            ImGui.SameLine(0, 0);

            var splitterScreenPos = ImGui.GetCursorScreenPos();
            ImGui.InvisibleButton("##vSplit", new Vector2(splitterW, bodyHeight));
            var splitHovered = ImGui.IsItemHovered();
            var splitActive  = ImGui.IsItemActive();

            if (splitActive)
            {
                leftPaneWidth = Math.Clamp(
                    leftPaneWidth + (ImGui.GetIO().MouseDelta.X / scale),
                    MinLeftPaneWidth, maxLeft);
            }
            if (splitHovered || splitActive)
                ImGui.SetMouseCursor(ImGuiMouseCursor.ResizeEw);

            var lineX     = splitterScreenPos.X + (splitterW * 0.5f);
            var lineTop   = splitterScreenPos.Y;
            var lineBot   = splitterScreenPos.Y + bodyHeight;
            var lineColor = (splitHovered || splitActive)
                ? ImGui.ColorConvertFloat4ToU32(Ui.UiTheme.GoldAccent)
                : ImGui.ColorConvertFloat4ToU32(Ui.UiTheme.SplitterIdle);
            var lineThick = splitActive ? 2.5f : (splitHovered ? 2.0f : 1.5f);
            ImGui.GetWindowDrawList().AddLine(
                new Vector2(lineX, lineTop), new Vector2(lineX, lineBot), lineColor, lineThick);

            ImGui.SameLine(0, 0);

            using (var right = ImRaii.Child("Right", new Vector2(0, bodyHeight), true))
            {
                if (right.Success)
                {
                    if (selectedPersona != null)
                        DrawSelectedPersonaDetails();
                    else
                        DrawSelectedOutfitDetails();
                }
            }
        }

        // Shade the footer strip (separator down to the window edge) so the action bar stands apart.
        var winPos = ImGui.GetWindowPos();
        var winSize = ImGui.GetWindowSize();
        ImGui.GetWindowDrawList().AddRectFilled(
            new Vector2(winPos.X, ImGui.GetCursorScreenPos().Y),
            winPos + winSize,
            ImGui.ColorConvertFloat4ToU32(Ui.UiTheme.FooterShade),
            ImGui.GetStyle().WindowRounding, ImDrawFlags.RoundCornersBottom);

        ImGui.Separator();
        DrawBottomButtons();
        DrawApplyByTagPopup();

        fileDialog.Draw();

        // Checked once per frame so it catches selection changes from anywhere (tree, gallery, random applies).
        if (selectedDesign != viewerFollowedDesign)
        {
            viewerFollowedDesign = selectedDesign;
            if (plugin.Configuration.ImageViewerFollowsSelection && selectedDesign is { } followId)
                plugin.ImageViewer.SyncTo(plugin.ImageStorage.GetCoverPath(followId));
        }
    }

    // A refresh in flight: the design list is fetched up front (one cheap call per provider), while
    // the per-design metadata calls are spread over framework ticks so a large collection doesn't
    // stall a frame. The previous CachedOutfits stay live until the new set is complete.
    private sealed class RefreshJob
    {
        public required IReadOnlyList<(IDesignProvider Provider, Guid NativeId, Guid AetherfitId)> Designs { get; init; }
        public required HashSet<DesignSource> FailedProviders { get; init; }
        public Dictionary<Guid, CachedOutfit> Metadata { get; } = new();
        public int Index;
    }

    private RefreshJob? activeRefresh;

    public bool IsRefreshing => activeRefresh != null;

    // Bumps whenever the design list changes - other windows use this to know when their own cached
    // per-design work (e.g. HealthReportWindow's findings) needs recomputing.
    internal int DesignListGeneration => designListGeneration;

    internal void RefreshDesigns()
    {
        var entries = new List<(IDesignProvider Provider, Guid NativeId, Guid AetherfitId)>();
        var leaves = new List<DesignLeaf>();
        var errors = new List<string>();
        var failedProviders = new HashSet<DesignSource>();
        var multipleProviders = plugin.DesignProviders.Count > 1;

        foreach (var provider in plugin.DesignProviders)
        {
            // A disabled source is never fetched at all - not just filtered from the tree afterward -
            // so it can't surface an error notice (e.g. Glamour Plate's "not loaded this zone") while
            // switched off. Unlike a genuine fetch failure (below), a disabled source is deliberately
            // left out of failedProviders too - see FinishRefresh, which only preserves a failed
            // provider's prior cache, not a disabled one's.
            if (!plugin.Configuration.IsProviderEnabled(provider.Source))
                continue;

            var result = provider.FetchDesignList();
            if (result.Error != null)
            {
                errors.Add(multipleProviders ? $"{provider.DisplayName}: {result.Error}" : result.Error);
                failedProviders.Add(provider.Source);
            }

            foreach (var info in result.Designs)
            {
                var aetherfitId = DesignIdentity.Resolve(plugin.Configuration, provider.Source, info.NativeId);
                entries.Add((provider, info.NativeId, aetherfitId));
                // Sources share the same tree by default (no per-provider top-level folder) - "Group
                // by source" (MainWindow.SourceTree.cs) is the opt-in view that separates them.
                leaves.Add(new DesignLeaf(aetherfitId, info.DisplayName, info.FullPath, info.Color, info.SourceSubGroup));
            }
        }

        // Total failure (nothing fetched at all) aborts entirely - CachedOutfits and everything keyed
        // off it stays exactly as-is rather than a redundant rebuild that would just reproduce the same
        // state. A *partial* failure (some providers succeeded) falls through instead: FinishRefresh
        // preserves whatever a failed provider's own designs already were, so one source's transient
        // error can't wipe another source's - or its own previous - cached data/favourites/tags.
        if (entries.Count == 0 && errors.Count > 0)
        {
            root = new FolderNode();
            designsCount = 0;
            designsError = errors[0];
            activeRefresh = null;
            designListGeneration++;
            return;
        }

        // The tree only needs the list, so it shows immediately; metadata streams in behind it.
        designLeafById = leaves.ToDictionary(l => l.Id);
        root = BuildFolderTree(leaves);
        designsCount = leaves.Count;
        designsError = errors.Count > 0 ? string.Join("\n", errors) : null;
        designListGeneration++;

        activeRefresh = new RefreshJob { Designs = entries, FailedProviders = failedProviders };
    }

    private void OnFrameworkUpdate(Dalamud.Plugin.Services.IFramework framework)
    {
        if (activeRefresh is not { } job)
            return;

        // A small per-tick budget keeps the game responsive while the metadata streams in.
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (job.Index < job.Designs.Count && sw.ElapsedMilliseconds < 4)
        {
            var (provider, nativeId, aetherfitId) = job.Designs[job.Index++];
            if (provider.FetchDesignMetadata(nativeId) is { } outfit)
            {
                outfit.Source = provider.Source;
                outfit.ProviderDesignId = nativeId;

                var meta = plugin.Configuration.GetOrSeedDesignMeta(aetherfitId, outfit.GlamourerDescription, outfit.GlamourerTags);
                outfit.Description = meta.Description;
                outfit.Tags = new List<string>(meta.Tags);
                outfit.LastAppliedAt = meta.LastApplied;
                outfit.WornCount = meta.WornCount;

                // Glamourer never stamps CreationDate/LastEdit for a design added via IPC, and doesn't
                // backfill them later either - fall back to when Aetherfit first saw it, recorded once.
                outfit.CreatedAt ??= plugin.Configuration.GetLocalCreatedAt(aetherfitId);
                if (outfit.CreatedAt is null)
                {
                    plugin.Configuration.RecordDesignCreated(aetherfitId);
                    outfit.CreatedAt = plugin.Configuration.GetLocalCreatedAt(aetherfitId);
                }
                outfit.LastEdit ??= outfit.CreatedAt;

                if (outfit.Source == DesignSource.Glamourer
                    && plugin.Configuration.GearImportOverrides.TryGetValue(aetherfitId, out var gearOverride))
                {
                    GearImportService.ApplyOverlay(outfit, gearOverride);
                }

                job.Metadata[aetherfitId] = outfit;

                if (!plugin.ImageStorage.HasCover(aetherfitId) && provider.GetNativeImagePath(nativeId) is { } nativeImagePath)
                    plugin.ImageStorage.SetCover(aetherfitId, nativeImagePath);
            }
        }

        if (job.Index >= job.Designs.Count)
            FinishRefresh(job);
    }

    private void FinishRefresh(RefreshJob job)
    {
        activeRefresh = null;

        // A provider that failed to fetch this round keeps whatever it last had cached, rather than
        // a transient error wiping its designs (and their favourites/hidden/tags/job associations)
        // out of Configuration entirely. A *disabled* provider gets no such preservation - disabling
        // a source is a deliberate choice to remove it from the library, not a transient error to ride
        // out, so its designs (and everything keyed off them) fall out of validIds below and get
        // pruned by the same cleanup that already handles a design no longer existing at all.
        var merged = new Dictionary<Guid, CachedOutfit>(job.Metadata);
        if (job.FailedProviders.Count > 0)
            foreach (var (existingId, outfit) in plugin.Configuration.CachedOutfits)
                if (job.FailedProviders.Contains(outfit.Source))
                    merged.TryAdd(existingId, outfit);

        plugin.Configuration.CachedOutfits = merged;
        plugin.OutfitCache.Save();

        // Mods might have changed since last time, so clear the affected-item caches and let the
        // "(Appearance affected by ...)" notes rebuild from fresh Penumbra data.
        plugin.Penumbra.ClearChangedItemsCache();
        affectedByCache.Clear();

        var validIds = new HashSet<Guid>(merged.Keys);

        // Persona covers share the same Guid-keyed image storage as design covers - CleanupRemovedDesigns
        // would otherwise sweep them as orphans, since persona ids never appear in merged.Keys.
        var personaIds = plugin.Configuration.CharacterLoginSettings.Values.SelectMany(s => s.Personas).Select(p => p.Id);
        plugin.ImageStorage.CleanupRemovedDesigns(new HashSet<Guid>(validIds.Concat(personaIds)));

        var staleJobAssociations = plugin.Configuration.DesignJobAssociations.Keys
            .Where(k => !validIds.Contains(k))
            .ToList();
        foreach (var stale in staleJobAssociations)
            plugin.Configuration.DesignJobAssociations.Remove(stale);

        var staleMeta = plugin.Configuration.DesignMeta.Keys
            .Where(k => !validIds.Contains(k))
            .ToList();
        foreach (var stale in staleMeta)
            plugin.Configuration.DesignMeta.Remove(stale);

        var staleLocalCreatedAt = plugin.Configuration.DesignLocalCreatedAt.Keys
            .Where(k => !validIds.Contains(k))
            .ToList();
        foreach (var stale in staleLocalCreatedAt)
            plugin.Configuration.DesignLocalCreatedAt.Remove(stale);

        var staleGearOverrides = plugin.Configuration.GearImportOverrides.Keys
            .Where(k => !validIds.Contains(k))
            .ToList();
        foreach (var stale in staleGearOverrides)
            plugin.Configuration.GearImportOverrides.Remove(stale);

        var staleHealthIgnores = plugin.Configuration.IgnoredHealthChecks.Keys
            .Where(k => !validIds.Contains(k))
            .ToList();
        foreach (var stale in staleHealthIgnores)
            plugin.Configuration.IgnoredHealthChecks.Remove(stale);

        plugin.Configuration.FavouriteDesigns.RemoveWhere(id => !validIds.Contains(id));
        plugin.Configuration.HiddenDesigns.RemoveWhere(id => !validIds.Contains(id));
        plugin.Configuration.AutomationWornTrackingExcluded.RemoveWhere(id => !validIds.Contains(id));
        CleanupStaleLayers(validIds);

        // DesignIdentityMap only ever grows otherwise (Configuration.cs) - the value, not the key, is
        // the Aetherfit-owned guid; the key is the provider's own native id.
        foreach (var map in plugin.Configuration.DesignIdentityMap.Values)
        {
            var staleNativeIds = map.Where(kv => !validIds.Contains(kv.Value)).Select(kv => kv.Key).ToList();
            foreach (var nativeId in staleNativeIds)
                map.Remove(nativeId);
        }

        // Nothing else sweeps per-character references (last-worn bookkeeping, persona assignments).
        foreach (var settings in plugin.Configuration.CharacterLoginSettings.Values)
        {
            if (settings.LastWornDesign is { } lastWorn && !validIds.Contains(lastWorn))
                settings.LastWornDesign = null;
            settings.LastWornLayers.RemoveAll(id => !validIds.Contains(id));
            settings.LastWornBeforeLayers.RemoveAll(id => !validIds.Contains(id));
            settings.RecentDesignHistory.RemoveAll(id => !validIds.Contains(id));

            foreach (var persona in settings.Personas)
            {
                persona.AssignedDesignIds.RemoveAll(id => !validIds.Contains(id));
                if (persona.DefaultDesignId is { } def && !validIds.Contains(def))
                    persona.DefaultDesignId = null;
                if (persona.PersonaBaseLayerId is { } baseLayer && !validIds.Contains(baseLayer))
                    persona.PersonaBaseLayerId = null;
            }
        }

        var staleVariants = plugin.Configuration.DesignVariants
            .Where(kv => !validIds.Contains(kv.Key) || !validIds.Contains(kv.Value.ParentId))
            .Select(kv => kv.Key)
            .ToList();
        foreach (var stale in staleVariants)
            plugin.Configuration.RemoveVariant(stale);

        // Every surviving variant's Description/Tags need to reflect inheritance before the UI reads
        // them this frame - the per-design overlay in OnFrameworkUpdate only ever sets a design's own
        // meta, since a variant's parent may not have been processed yet at that point in the stream.
        foreach (var variantId in plugin.Configuration.DesignVariants.Keys)
            plugin.Configuration.ApplyVariantTagDescriptionFallback(variantId);

        if (selectedDesign is { } sid && !validIds.Contains(sid))
            selectedDesign = null;

        if (selectedPersona is { } pid)
        {
            var stillExists = Plugin.PlayerState.IsLoaded
                && plugin.Configuration.CharacterLoginSettings.TryGetValue(Plugin.PlayerState.ContentId, out var loginSettings)
                && loginSettings.Personas.Any(p => p.Id == pid);
            if (!stillExists)
                selectedPersona = null;
        }

        plugin.Configuration.Save();

        // Metadata feeds the filters and detail panes, so the cached visible list must rebuild.
        designListGeneration++;
    }

    // sortAlphabetically: false for Gallery Mode's folder grouping, which walks its designs already in
    // the gallery's own sort order (and favourites-pin ordering) and wants to keep it, same reasoning as
    // GalleryTagGroups/GalleryJobGroups walking cachedVisible directly instead of re-sorting.
    private static FolderNode BuildFolderTree(IEnumerable<DesignLeaf> leaves, bool sortAlphabetically = true)
    {
        var newRoot = new FolderNode();
        foreach (var leaf in leaves)
        {
            var node = newRoot;
            foreach (var segment in SplitFolderPath(leaf.FullPath))
            {
                if (!node.Folders.TryGetValue(segment, out var child))
                {
                    child = new FolderNode();
                    node.Folders[segment] = child;
                }
                node = child;
            }
            node.Designs.Add(leaf);
        }

        if (sortAlphabetically)
            SortNodeDesigns(newRoot);
        return newRoot;
    }

    private static IEnumerable<string> SplitFolderPath(string fullPath)
    {
        var parts = fullPath.Split('/');
        for (var i = 0; i < parts.Length - 1; i++)
        {
            if (!string.IsNullOrEmpty(parts[i]))
                yield return parts[i];
        }
    }

    private static void SortNodeDesigns(FolderNode node)
    {
        node.Designs.Sort((a, b) => NaturalStringComparer.OrdinalIgnoreCase.Compare(a.DisplayName, b.DisplayName));
        foreach (var child in node.Folders.Values)
            SortNodeDesigns(child);
    }

    // The toolbar across the top, the same in both modes: data actions left, status and settings right.
    private void DrawTopToolbar()
    {
        var style = ImGui.GetStyle();

        using (ImRaii.Disabled(IsRefreshing))
        {
            if (IconTextButton(FontAwesomeIcon.Sync, "Refresh"))
                RefreshDesigns();
        }
        ImGui.SameLine();

        if (IconTextButton(FontAwesomeIcon.Plus, "Create", dropdown: true))
            OpenCreateNewDesignMenu();
        DrawCreateOverlaysOnce();
        ImGui.SameLine();

        // Each dropdown's individual entries disable themselves against their own relevant busy
        // flag (see DrawSharePopup/DrawOpenGalleryPopup) rather than gating the whole button, so
        // e.g. waiting on a live-share peer doesn't lock out an unrelated plain export/import.
        if (IconTextButton(FontAwesomeIcon.Upload, "Export Gallery", dropdown: true))
            ImGui.OpenPopup("##sharePopup");
        DrawSharePopup();
        ImGui.SameLine();

        if (IconTextButton(FontAwesomeIcon.FolderOpen, "Import", dropdown: true))
            ImGui.OpenPopup("##openGalleryPopup");
        DrawOpenGalleryPopup();
        ImGui.SameLine();

        if (IconTextButton(FontAwesomeIcon.Stethoscope, "Reports", dropdown: true, warning: HasHealthIssues(),
                warningTooltip: "Some designs have health issues"))
            ImGui.OpenPopup("##reportsPopup");
        DrawReportsPopup();
        ImGui.SameLine();

        if (IconTextButton(FontAwesomeIcon.Images, "Batch Screenshot"))
            plugin.ToggleBatchScreenshotUi();
        ImGui.SameLine();

        if (IconTextButton(FontAwesomeIcon.Robot, "Automations", dropdown: true, warning: HasAutomationsIssues(),
                warningTooltip: "Automations has configuration issues - open it for details",
                suffix: AutomationsStateSuffix()))
            ImGui.OpenPopup("##automationsQuickPopup");
        // Its content is tall enough that ImGui's default mouse-anchored popup placement can flip it
        // somewhere disconnected from the button - anchor it explicitly instead, like a real dropdown.
        ImGui.SetNextWindowPos(new Vector2(ImGui.GetItemRectMin().X, ImGui.GetItemRectMax().Y));
        // Without a starting width, the TextWrapped disclaimers inside wrap to ~0 width on the popup's
        // first frame (one word per line), flashing tall before it settles - same width as the full window.
        ImGui.SetNextWindowSize(new Vector2(480 * ImGuiHelpers.GlobalScale, 0), ImGuiCond.Appearing);
        using (var automationsPopup = ImRaii.Popup("##automationsQuickPopup"))
        {
            if (automationsPopup.Success)
                plugin.DrawAutomationsQuickControls();
        }

        var countText = IsRefreshing && activeRefresh is { } job
            ? $"Loading {job.Index}/{designsCount}..."
            : designsCount == 1 ? "1 design" : $"{designsCount} designs";
        float gearW;
        using (Plugin.PluginInterface.UiBuilder.IconFontFixedWidthHandle.Push())
            gearW = ImGui.CalcTextSize(FontAwesomeIcon.Cog.ToIconString()).X + (style.FramePadding.X * 2);
        var countW = ImGui.CalcTextSize(countText).X;

        ImGui.SameLine(ImGui.GetContentRegionMax().X - gearW - style.ItemSpacing.X - countW);
        ImGui.AlignTextToFramePadding();
        ImGui.TextDisabled(countText);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(HiddenDesignsTooltipText());
        ImGui.SameLine();
        if (ImGuiComponents.IconButton(FontAwesomeIcon.Cog))
            plugin.ToggleConfigUi();
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Settings");

        DrawAutomationsActiveRuleLine();
    }

    // Shared by the toolbar's own design count and Gallery Mode's (MainWindow.GalleryMode.cs).
    private string HiddenDesignsTooltipText()
    {
        var hiddenCount = plugin.Configuration.HiddenDesigns.Count;
        return hiddenCount switch
        {
            0 => "No designs are hidden.",
            1 => "1 design is hidden - toggle \"Hidden\" in Filters to see it.",
            _ => $"{hiddenCount} designs are hidden - toggle \"Hidden\" in Filters to see them.",
        };
    }

    // ON/OFF baked right into the toolbar button itself - the at-a-glance indicator. Snooze overrides
    // "ON" specifically (not "OFF" - a snooze only ever does anything while Automations is otherwise on,
    // see AutomationService.OnFrameworkTick's own early-out), so it isn't mistaken for "still applying."
    private (string Text, Vector4 Color)? AutomationsStateSuffix()
    {
        if (!Plugin.PlayerState.IsLoaded)
            return null;

        var settings = plugin.Configuration.GetOrCreateLoginSettings(Plugin.PlayerState.ContentId);
        if (settings.AutomationsEnabled && plugin.Automation.IsSnoozed)
        {
            if (plugin.Automation.SnoozeRemaining is { } remaining)
            {
                var minutes = (int)Math.Ceiling(remaining.TotalMinutes);
                return ($"SNOOZED ({(minutes >= 1 ? $"{minutes}m" : "<1m")})", UiTheme.CautionText);
            }
            if (plugin.Automation.SnoozeEventDescription is { } description)
                return ($"SNOOZED (until {description})", UiTheme.CautionText);
        }

        return settings.AutomationsEnabled ? ("ON", UiTheme.StateOn) : ("OFF", UiTheme.StateOff);
    }

    // Which rule is currently applying, if any - the ON/OFF state itself is already shown on the button above.
    private void DrawAutomationsActiveRuleLine()
    {
        if (!Plugin.PlayerState.IsLoaded)
            return;

        var settings = plugin.Configuration.GetOrCreateLoginSettings(Plugin.PlayerState.ContentId);
        if (settings.AutomationsEnabled && plugin.Automation.CurrentRuleName is { } activeName)
        {
            ImGui.TextDisabled("Automations:");
            ImGui.SameLine();
            ImGui.TextColored(UiTheme.GoldAccent, $"currently applying \"{activeName}\"");
        }

        if (settings.AutomationsEnabled && plugin.Automation.CurrentDisableRuleName is { } activeDisableName)
        {
            ImGui.TextDisabled("Automations:");
            ImGui.SameLine();
            ImGui.TextColored(UiTheme.GoldAccent, $"currently disabling \"{activeDisableName}\"");
        }
    }

    private bool HasAutomationsIssues()
    {
        if (!Plugin.PlayerState.IsLoaded
            || !plugin.Configuration.CharacterLoginSettings.TryGetValue(Plugin.PlayerState.ContentId, out var settings)
            || !settings.AutomationsEnabled)
            return false;

        return settings.AutomationRules.Count == 0
            || settings.AutomationRules.Any(r => plugin.Automation.GetRuleIssues(r).Count > 0);
    }

    private static float IconTextButtonWidth(FontAwesomeIcon icon, string label, bool dropdown = false,
        bool warning = false, (string Text, Vector4 Color)? suffix = null)
    {
        var style = ImGui.GetStyle();
        float iconW, warningW;
        using (Plugin.PluginInterface.UiBuilder.IconFontFixedWidthHandle.Push())
        {
            iconW = ImGui.CalcTextSize(icon.ToIconString()).X;
            warningW = warning ? style.ItemInnerSpacing.X + ImGui.CalcTextSize(FontAwesomeIcon.ExclamationTriangle.ToIconString()).X : 0f;
        }
        var suffixW = suffix != null ? style.ItemInnerSpacing.X + ImGui.CalcTextSize(suffix.Value.Text).X : 0f;
        var caretW = dropdown ? style.ItemInnerSpacing.X + (ImGui.GetFontSize() * 0.5f) : 0f;
        return (style.FramePadding.X * 2) + iconW + style.ItemInnerSpacing.X + ImGui.CalcTextSize(label).X + suffixW + warningW + caretW;
    }

    // Icon + label button, with a caret when it opens a menu and/or a trailing warning icon+tooltip.
    // Drawn by hand because a single ImGui button can't mix the icon font with the text font.
    internal static bool IconTextButton(FontAwesomeIcon icon, string label, bool dropdown = false,
        bool warning = false, string? warningTooltip = null, (string Text, Vector4 Color)? suffix = null)
    {
        var style = ImGui.GetStyle();
        var iconStr = icon.ToIconString();
        float iconW;
        using (Plugin.PluginInterface.UiBuilder.IconFontFixedWidthHandle.Push())
            iconW = ImGui.CalcTextSize(iconStr).X;
        var textW = ImGui.CalcTextSize(label).X;
        var caretHalf = ImGui.GetFontSize() * 0.25f;

        var clicked = ImGui.Button($"##iconText{label}", new Vector2(IconTextButtonWidth(icon, label, dropdown, warning, suffix), 0));
        var hovered = ImGui.IsItemHovered();
        var min = ImGui.GetItemRectMin();
        var max = ImGui.GetItemRectMax();
        var dl = ImGui.GetWindowDrawList();
        var color = ImGui.GetColorU32(ImGuiCol.Text);
        var x = min.X + style.FramePadding.X;
        var textY = min.Y + style.FramePadding.Y;

        using (Plugin.PluginInterface.UiBuilder.IconFontFixedWidthHandle.Push())
            dl.AddText(new Vector2(x, textY), color, iconStr);
        x += iconW + style.ItemInnerSpacing.X;
        dl.AddText(new Vector2(x, textY), color, label);
        x += textW;

        if (suffix != null)
        {
            x += style.ItemInnerSpacing.X;
            dl.AddText(new Vector2(x, textY), ImGui.GetColorU32(suffix.Value.Color), suffix.Value.Text);
            x += ImGui.CalcTextSize(suffix.Value.Text).X;
        }

        if (warning)
        {
            x += style.ItemInnerSpacing.X;
            using (Plugin.PluginInterface.UiBuilder.IconFontFixedWidthHandle.Push())
            {
                dl.AddText(new Vector2(x, textY), ImGui.GetColorU32(UiTheme.ErrorText), FontAwesomeIcon.ExclamationTriangle.ToIconString());
                x += ImGui.CalcTextSize(FontAwesomeIcon.ExclamationTriangle.ToIconString()).X;
            }
        }

        if (dropdown)
        {
            x += style.ItemInnerSpacing.X;
            var centerY = (min.Y + max.Y) * 0.5f;
            dl.AddTriangleFilled(
                new Vector2(x, centerY - (caretHalf * 0.5f)),
                new Vector2(x + (caretHalf * 2f), centerY - (caretHalf * 0.5f)),
                new Vector2(x + caretHalf, centerY + (caretHalf * 0.75f)),
                color);
        }

        if (warning && hovered && warningTooltip != null)
            ImGui.SetTooltip(warningTooltip);

        return clicked;
    }

    // The "Reports" dropdown: Health Report keeps its own at-a-glance warning icon/tooltip when it has
    // issues, matching the same signal already shown on the toolbar button itself.
    private void DrawReportsPopup()
    {
        using var popup = ImRaii.Popup("##reportsPopup");
        if (!popup.Success)
            return;

        var hasHealthIssues = HasHealthIssues();
        var healthClicked = ImGui.MenuItem("Health Report");
        var healthHovered = ImGui.IsItemHovered();
        if (hasHealthIssues)
        {
            ImGui.SameLine();
            DesignDetailView.DrawFontAwesome(FontAwesomeIcon.ExclamationTriangle, UiTheme.ErrorText);
        }
        if (healthHovered && hasHealthIssues)
            ImGui.SetTooltip("Some designs have health issues");
        if (healthClicked)
            plugin.ToggleHealthReportUi();

        if (ImGui.MenuItem("Design Layer Report"))
            plugin.ToggleDesignLayerReportUi();

        if (ImGui.MenuItem("Wardrobe Analytics"))
            plugin.ToggleWardrobeAnalyticsUi();

        if (ImGui.MenuItem("Orphaned Mods"))
            plugin.ToggleOrphanedModsUi();
    }

    // The "Share your Designs" dropdown: export everything, or just the designs left after the active filters.
    private void DrawSharePopup()
    {
        using var popup = ImRaii.Popup("##sharePopup");
        if (!popup.Success)
            return;

        DrawExportMenu("Create Bundle File", "Export every cached design.",
            () => OpenExportGalleryDialog(), ids => OpenExportGalleryDialog(ids));
        DrawExportMenu("Export Look Book", "A printable PDF of design covers - for showing off, not re-importing.",
            () => OpenExportLookBookDialog(), ids => OpenExportLookBookDialog(ids));

        ImGui.Separator();

        var liveSharingEnabled = plugin.FeatureFlags.EnableLiveSharing;

        // Not gated on IsBusy: if a share is already running, clicking this just reopens the modal
        // on its current state (pairing code, progress, etc.) instead of starting a new one - the
        // only way back in after the popup's been dismissed by clicking away.
        using (ImRaii.Disabled(!liveSharingEnabled))
        {
            if (ImGui.Selectable("Share Live..."))
                OpenShareLiveDialog();
        }
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(!liveSharingEnabled
                ? "Live sharing is temporarily disabled."
                : plugin.LiveShare.IsBusy
                    ? "Reopen the share in progress."
                    : "Share your gallery directly with another online player.");
    }

    // "All Designs" / "Filtered Designs" (disabled unless a filter is active), shared by DrawSharePopup's
    // bundle and look-book export menus.
    private void DrawExportMenu(string menuLabel, string allTooltip, Action onAll, Action<HashSet<Guid>> onFiltered)
    {
        if (!ImGui.BeginMenu(menuLabel))
            return;

        if (ImGui.MenuItem("All Designs"))
            onAll();
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(allTooltip);

        var hasFilter = HasAnyFilter;
        using (ImRaii.Disabled(!hasFilter))
        {
            if (ImGui.MenuItem("Filtered Designs"))
                onFiltered(CollectVisibleDesignIds());
        }
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(hasFilter
                ? "Export only the designs currently shown by the active filters."
                : "Set a filter first to export only the designs that remain visible.");

        ImGui.EndMenu();
    }

    private void DrawBottomButtons()
    {
        var style = ImGui.GetStyle();
        const string applyLabel = "Apply Selected";
        const string randomLabel = "Apply Random";
        const string byTagLabel = "Apply Random By Tag(s)";

        var hasIncompatibleSelection = selectedDesign is { } warnId
            && plugin.Configuration.CachedOutfits.TryGetValue(warnId, out var warnOutfit)
            && plugin.GameData.DesignHasAnyIncompatibleItems(warnOutfit);
        const string incompatibleTooltip = "This design can only be partially applied on your current character.";

        var applyW = IconTextButtonWidth(FontAwesomeIcon.Check, applyLabel, warning: hasIncompatibleSelection);
        var randomW = IconTextButtonWidth(FontAwesomeIcon.Random, randomLabel);
        var byTagW = IconTextButtonWidth(FontAwesomeIcon.Tags, byTagLabel);
        var rightTotal = applyW + randomW + byTagW + 2 * style.ItemSpacing.X;

        if (IconTextButton(FontAwesomeIcon.Undo, "Revert Appearance"))
            RevertAppearance();
        ImGui.SameLine();

        var avail = ImGui.GetContentRegionAvail().X;
        ImGui.SetCursorPosX(ImGui.GetCursorPosX() + Math.Max(0, avail - rightTotal));

        var hasSelection = selectedDesign is { } sid
                        && plugin.Configuration.CachedOutfits.ContainsKey(sid);

        using (ImRaii.Disabled(!hasSelection))
        {
            if (IconTextButton(FontAwesomeIcon.Check, applyLabel, warning: hasIncompatibleSelection, warningTooltip: incompatibleTooltip)
                && selectedDesign is { } id)
                ApplyDesignById(id);
        }
        ImGui.SameLine();

        if (IconTextButton(FontAwesomeIcon.Random, randomLabel))
        {
            var err = HasAnyFilter ? ApplyRandomFilteredDesign() : ApplyRandomDesign();
            if (err != null) Plugin.ChatGui.PrintError($"{Plugin.ChatPrefix}{err}");
        }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(HasAnyFilter
                ? "Picks from matching designs. With Hidden on, only hidden designs qualify."
                : "Picks from available, non-hidden designs. Set a filter to narrow the selection.");
        ImGui.SameLine();

        using (ImRaii.Disabled(!AnyDesignHasTags()))
        {
            if (IconTextButton(FontAwesomeIcon.Tags, byTagLabel))
            {
                RebuildAvailableTags();
                ImGui.OpenPopup(ApplyByTagPopupId);
            }
        }
    }

    private bool cachedHasHealthIssues;
    private int cachedHealthIssuesGeneration = -1;
    private int cachedHealthIssuesIgnoreVersion = -1;

    private bool HasHealthIssues()
    {
        if (cachedHealthIssuesGeneration != designListGeneration || cachedHealthIssuesIgnoreVersion != plugin.Configuration.HealthCheckIgnoreVersion)
        {
            cachedHasHealthIssues = plugin.HealthReport.FindMissingModAssociations().Count > 0
                || plugin.HealthReport.FindBrokenItems().Count > 0
                || plugin.HealthReport.FindIncompatibleDesigns().Count > 0
                || plugin.HealthReport.FindDuplicates().Count > 0
                || (Plugin.PlayerState.IsLoaded
                    && plugin.Configuration.GetOrCreateLoginSettings(Plugin.PlayerState.ContentId)
                        .AutomationRules.Any(r => plugin.Automation.GetRuleIssues(r).Count > 0));
            cachedHealthIssuesGeneration = designListGeneration;
            cachedHealthIssuesIgnoreVersion = plugin.Configuration.HealthCheckIgnoreVersion;
        }
        return cachedHasHealthIssues;
    }

    private bool cachedAnyHasTags;
    private int cachedAnyHasTagsGeneration = -1;

    private bool AnyDesignHasTags()
    {
        if (cachedAnyHasTagsGeneration != designListGeneration)
        {
            cachedAnyHasTags = plugin.Configuration.CachedOutfits.Values.Any(o => o.Tags.Count > 0);
            cachedAnyHasTagsGeneration = designListGeneration;
        }
        return cachedAnyHasTags;
    }

    private void RebuildAvailableTags()
    {
        availableTagsForPopup = plugin.Configuration.DistinctSortedTags();

        selectedTagsForApply.RemoveWhere(t => !availableTagsForPopup.Contains(t, StringComparer.OrdinalIgnoreCase));
    }

    private void DrawApplyByTagPopup()
    {
        using var popup = ImRaii.Popup(ApplyByTagPopupId);
        if (!popup.Success)
            return;

        if (availableTagsForPopup.Count == 0)
        {
            ImGui.Text("No designs have any tags assigned in Glamourer.");
            ImGui.Spacing();
            if (ImGui.Button("Close"))
                ImGui.CloseCurrentPopup();
            return;
        }

        ImGui.Text("Pick tags to match (all of):");
        ImGui.Separator();

        var scrollSize = new Vector2(
            220 * ImGuiHelpers.GlobalScale,
            200 * ImGuiHelpers.GlobalScale);

        using (var scroll = ImRaii.Child("TagsScroll", scrollSize, true))
        {
            if (scroll.Success)
            {
                foreach (var tag in availableTagsForPopup)
                {
                    var isSelected = selectedTagsForApply.Contains(tag);
                    if (ImGui.Checkbox(tag, ref isSelected))
                    {
                        if (isSelected) selectedTagsForApply.Add(tag);
                        else selectedTagsForApply.Remove(tag);
                    }
                }
            }
        }

        ImGui.Spacing();

        using (ImRaii.Disabled(selectedTagsForApply.Count == 0))
        {
            if (ImGui.Button("Apply Random Matching Design"))
            {
                var err = ApplyRandomByTags(selectedTagsForApply);
                if (err != null) Plugin.ChatGui.PrintError($"{Plugin.ChatPrefix}{err}");
                ImGui.CloseCurrentPopup();
            }
        }
        ImGui.SameLine();
        if (ImGui.Button("Cancel"))
            ImGui.CloseCurrentPopup();
    }

    public void RevertAppearance() => plugin.DesignApply.RevertAppearance();

    private void ApplyDesignById(Guid id) => plugin.DesignApply.ApplyDesignById(id);

    // Shared by Edit Mode and Cover Mode's left pane. A source erroring doesn't mean nothing is
    // available - only block the whole pane when every source failed and there's genuinely nothing to
    // show (designsCount == 0); otherwise the error is just a heads-up shown alongside whatever other
    // sources did succeed. Returns true if the caller should stop drawing.
    private bool DrawDesignsUnavailableBanner()
    {
        if (designsError != null && designsCount == 0)
        {
            ImGui.TextWrapped("No design sources are currently available.");
            ImGui.TextDisabled(designsError);
            return true;
        }

        if (designsCount == 0)
        {
            ImGui.Text("No designs found.");
            return true;
        }

        if (designsError != null)
        {
            ImGui.TextWrapped(designsError);
            ImGui.Spacing();
        }

        return false;
    }

    // Selecting the applied design in the tree/gallery is common to every Apply* wrapper below.
    private string? Track(DesignApplyService.ApplyResult result)
    {
        if (result.DesignId is { } id) selectedDesign = id;
        return result.Error;
    }

    public string? ReapplyLastWorn(bool quiet = false) => Track(plugin.DesignApply.ReapplyLastWorn(quiet));

    public string? ApplyRandomDesign() => Track(plugin.DesignApply.ApplyRandomDesign());

    // Only the main window button uses the active filters.
    private string? ApplyRandomFilteredDesign()
    {
        // During a refresh the tree is already new while CachedOutfits, which most filters read, is still the old set.
        if (IsRefreshing)
            return "Designs are still loading. Try again when the refresh finishes.";

        return Track(plugin.DesignApply.ApplyRandomFrom(CollectVisibleDesignIds()));
    }

    public string? ApplyRandomByTags(IReadOnlyCollection<string> tags, bool favouritesOnly = false)
        => Track(plugin.DesignApply.ApplyRandomByTags(tags, favouritesOnly));

    public string? ApplyDesignByName(string name) => Track(plugin.DesignApply.ApplyByName(name));

    public string? ApplyRandomFavourite(bool matchCurrentJob) => Track(plugin.DesignApply.ApplyRandomFavourite(matchCurrentJob));

    public string? ApplyRandomByCurrentJob() => Track(plugin.DesignApply.ApplyRandomByCurrentJob());

    public string? ApplyPersonaByName(string personaName, string? designName)
    {
        var result = plugin.PersonaApply.ApplyByName(personaName, designName);
        if (result.PersonaId is { } id)
        {
            selectedPersona = id;
            selectedDesign = null;
        }
        return result.Error;
    }

    private sealed class FolderNode
    {
        public SortedDictionary<string, FolderNode> Folders { get; } = new(NaturalStringComparer.OrdinalIgnoreCase);
        public List<DesignLeaf> Designs { get; } = new();
    }

    // SourceSubGroup is display-only grouping above "folder path" - null for every provider except
    // SimpleGlamourSwitcher (see MainWindow.SourceTree.cs / MainWindow.GallerySourceGroups.cs, the only
    // consumers of this field). Never persisted, rebuilt fresh every refresh like FullPath itself.
    private sealed record DesignLeaf(Guid Id, string DisplayName, string FullPath, uint Color, string? SourceSubGroup = null);
}
