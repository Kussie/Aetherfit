using System;
using System.Collections.Generic;
using System.Linq;
using Aetherfit.Services.Integrations;
using Aetherfit.Utils;
using Glamourer.Api.Enums;
using Penumbra.Api.Enums;

namespace Aetherfit.Services.Designs;

public sealed class DesignApplyService
{
    private const int RecentHistoryCap = 10;

    private readonly Plugin plugin;
    private bool applyingLayer;

    public DesignApplyService(Plugin plugin) => this.plugin = plugin;

    public readonly record struct ApplyResult(Guid? DesignId, string? Error)
    {
        public static ApplyResult Ok(Guid id) => new(id, null);
        public static ApplyResult Fail(string error) => new(null, error);
    }

    // Every no-op guard clause below both logs and returns a failure - one place to do both.
    private static ApplyResult Fail(string msg)
    {
        Plugin.Log.Info(msg);
        return ApplyResult.Fail(msg);
    }

    public void ApplyDesignById(Guid id, bool recordLastApplied = true, bool viaAutomation = false)
    {
        var beforeLayers = applyingLayer ? new List<Guid>() : PickLayers(id, isBefore: true);
        var afterLayers = applyingLayer ? new List<Guid>() : PickLayers(id, isBefore: false);

        // Goes on before even the "Applied Before" layers, so it sits at the very bottom of the stack.
        if (!applyingLayer && ResolveBaseLayer(id) is { } baseLayerId)
            beforeLayers.Insert(0, baseLayerId);

        ApplyDesignCore(id, beforeLayers, afterLayers, recordLastApplied: recordLastApplied, viaAutomation: viaAutomation);
    }

    // A design can only be picked as a Base Design Layer if it still exists and its provider supports
    // layering - same restriction as PickLayers below.
    private Guid? ResolveBaseLayer(Guid baseId)
    {
        if (!plugin.Configuration.EnableRandomLayers)
            return null;

        if (plugin.Configuration.ResolveBaseDesignLayer(baseId) is not { } layerId)
            return null;

        return SupportsLayers(layerId) ? layerId : null;
    }

    // Applies a single design purely as a layer on top of whatever's currently worn, without a full base
    // apply of its own - used by persona/Default activation. Not "actively chosen," so it doesn't count
    // toward last-worn bookkeeping (mirrors how a restored/preview apply elsewhere in this file opts out too).
    public void ApplyLayerOnly(Guid designId) => ApplyLayers(new List<Guid> { designId });

    // Applies just one equipment slot from a design onto the character's current outfit, leaving
    // everything else worn untouched. Bypasses ApplyDesignCore on purpose - none of its "before base
    // apply" side effects (temp-setting resets, layers, variant inheritance, last-worn bookkeeping)
    // belong to a single-slot tweak.
    public void ApplySingleEquipmentSlot(Guid designId, EquipmentSlot slot, string slotLabel)
    {
        var name = plugin.Configuration.ResolveDesignName(designId);
        if (!plugin.Configuration.CachedOutfits.TryGetValue(designId, out var outfit))
        {
            Plugin.ChatGui.PrintError($"{Plugin.ChatPrefix}Failed to apply {slotLabel}: design not found.");
            return;
        }

        if (!plugin.Configuration.IsProviderEnabled(outfit.Source))
        {
            Plugin.ChatGui.PrintError($"{Plugin.ChatPrefix}Failed to apply {slotLabel} from \"{name}\": its source is currently disabled.");
            return;
        }

        var slotData = outfit.Equipment.FirstOrDefault(e => e.Slot == slot);
        if (slotData == null)
        {
            Plugin.ChatGui.PrintError($"{Plugin.ChatPrefix}\"{name}\" doesn't have a {slotLabel} item saved.");
            return;
        }

        // Applied even if the design's own Apply flag for this slot is off - the user asked for just
        // this slot specifically, which is a more targeted ask than the design's own default.
        var itemName = plugin.GameData.ResolveItemName(slotData.ItemId);
        ApplySingleSlotMod(plugin.Attribution.Build(outfit).Items.GetValueOrDefault(itemName));
        plugin.Glamourer.ApplySingleEquipmentSlot(designId, slotData, $"{slotLabel} from {name}");
    }

    public void ApplySingleBonusItem(Guid designId, string bonusSlotKey, string slotLabel)
    {
        var name = plugin.Configuration.ResolveDesignName(designId);
        if (!plugin.Configuration.CachedOutfits.TryGetValue(designId, out var outfit))
        {
            Plugin.ChatGui.PrintError($"{Plugin.ChatPrefix}Failed to apply {slotLabel}: design not found.");
            return;
        }

        if (!plugin.Configuration.IsProviderEnabled(outfit.Source))
        {
            Plugin.ChatGui.PrintError($"{Plugin.ChatPrefix}Failed to apply {slotLabel} from \"{name}\": its source is currently disabled.");
            return;
        }

        var bonusData = outfit.BonusItems.FirstOrDefault(b => b.Slot == bonusSlotKey);
        if (bonusData == null)
        {
            Plugin.ChatGui.PrintError($"{Plugin.ChatPrefix}\"{name}\" doesn't have a {slotLabel} item saved.");
            return;
        }

        var itemName = plugin.GameData.ResolveBonusItemName(bonusData.Slot, bonusData.ItemId);
        ApplySingleSlotMod(plugin.Attribution.Build(outfit).Items.GetValueOrDefault(itemName));
        plugin.Glamourer.ApplySingleBonusItem(designId, bonusData, $"{slotLabel} from {name}");
    }

    // Un-wear counterparts to ApplySingleEquipmentSlot/ApplySingleBonusItem above - not tied to any
    // particular design, since unequipping just clears whatever's currently worn in that slot. Also
    // drops the single-slot mod association, if any, since nothing's left at the slot for it to apply to.
    public void RemoveSingleEquipmentSlot(EquipmentSlot slot, string slotLabel)
    {
        ApplySingleSlotMod(null);
        plugin.Glamourer.RemoveSingleEquipmentSlot(slot, slotLabel);
    }

    public void RemoveSingleBonusItem(string bonusSlotKey, string slotLabel)
    {
        ApplySingleSlotMod(null);
        plugin.Glamourer.RemoveSingleBonusItem(bonusSlotKey, slotLabel);
    }

    // Own lock key for automation Disable, distinct from SingleSlotModKey below and every other range -
    // additive across multiple designs/mods at once, never blanket-cleared mid-use.
    private const int DisableModKey = -0x41454401;

    // The "undo" counterpart to ApplyDesignById - clears this design's own equipment/mods, one-way (see
    // AutomationRuleMode.Disable). No-ops if it's currently bundled as a layer of whatever's worn -
    // LastWornLayers/LastWornBeforeLayers reflects what a random layer-slot pool actually picked, not
    // just what's structurally possible.
    public void DisableDesign(Guid id, bool quiet = false)
    {
        if (!plugin.Configuration.CachedOutfits.TryGetValue(id, out var outfit))
            return;

        if (Plugin.PlayerState.IsLoaded
            && plugin.Configuration.CharacterLoginSettings.TryGetValue(Plugin.PlayerState.ContentId, out var settings)
            && (settings.LastWornLayers.Contains(id) || settings.LastWornBeforeLayers.Contains(id)))
        {
            Plugin.Log.Info($"Automations: skipped disabling \"{plugin.Configuration.ResolveDesignName(id)}\" - bundled as a layer of what's currently worn.");
            return;
        }

        var attribution = plugin.Attribution.Build(outfit);
        var modsToDisable = new Dictionary<string, CachedMod>(StringComparer.Ordinal);
        foreach (var e in outfit.Equipment.Where(e => e.Apply))
            if (attribution.Items.TryGetValue(plugin.GameData.ResolveItemName(e.ItemId), out var mod))
                modsToDisable[mod.Directory] = mod;
        foreach (var b in outfit.BonusItems.Where(b => b.Apply))
            if (attribution.Items.TryGetValue(plugin.GameData.ResolveBonusItemName(b.Slot, b.ItemId), out var mod))
                modsToDisable[mod.Directory] = mod;

        foreach (var mod in modsToDisable.Values)
        {
            var modSettings = mod.Settings.ToDictionary(kv => kv.Key,
                kv => (IReadOnlyList<string>)kv.Value.Split(", ", StringSplitOptions.RemoveEmptyEntries));
            var result = plugin.Penumbra.SetTemporaryModSettingsPlayer(mod.Directory, false, mod.Priority,
                modSettings, "Aetherfit (automation disable)", DisableModKey);
            if (result != PenumbraApiEc.Success)
                Plugin.Log.Warning("Failed to force-disable {Mod} for automation disable: {Result}", mod.Directory, result);
        }

        var name = plugin.Configuration.ResolveDesignName(id);
        foreach (var e in outfit.Equipment.Where(e => e.Apply))
            plugin.Glamourer.RemoveSingleEquipmentSlot(e.Slot, $"{e.Slot} ({name})", quiet);
        foreach (var b in outfit.BonusItems.Where(b => b.Apply))
            plugin.Glamourer.RemoveSingleBonusItem(b.Slot, $"{b.Slot} ({name})", quiet);
    }

    public void ApplySingleCustomization(Guid designId, string customizeKey, string slotLabel)
    {
        var name = plugin.Configuration.ResolveDesignName(designId);
        if (!plugin.Configuration.CachedOutfits.TryGetValue(designId, out var outfit))
        {
            Plugin.ChatGui.PrintError($"{Plugin.ChatPrefix}Failed to apply {slotLabel}: design not found.");
            return;
        }

        if (!plugin.Configuration.IsProviderEnabled(outfit.Source))
        {
            Plugin.ChatGui.PrintError($"{Plugin.ChatPrefix}Failed to apply {slotLabel} from \"{name}\": its source is currently disabled.");
            return;
        }

        var customization = outfit.Customizations.FirstOrDefault(c => c.Key == customizeKey);
        if (customization == null)
        {
            Plugin.ChatGui.PrintError($"{Plugin.ChatPrefix}\"{name}\" doesn't have {slotLabel} saved.");
            return;
        }

        ApplySingleSlotMod(customizeKey == "Hairstyle" ? plugin.Attribution.Build(outfit).Hairstyle : null);
        plugin.Glamourer.ApplySingleCustomization(designId, customization, $"{slotLabel} from {name}");
    }

    // Own lock key, distinct from Glamourer's own two (-1610/-6160, see GlamourerService.TemporarySettingsKeys)
    // and SGS's per-slot range (SimpleGlamourSwitcherService.KeyBase) - only ever one slot at a time here,
    // so a single fixed key is enough.
    private const int SingleSlotModKey = -0x41455301;

    // ApplyEquipmentState/ApplySingleEquipmentSlot never gets Glamourer's own automatic mod-association
    // handling the way a full ApplyDesign(by GUID) does, so the associated mod has to be pushed to
    // Penumbra ourselves first - same mechanism SimpleGlamourSwitcherService.ApplySlotMods already uses.
    private void ApplySingleSlotMod(CachedMod? mod)
    {
        plugin.Penumbra.RemoveAllTemporaryModSettingsPlayer(SingleSlotModKey);

        if (mod == null)
            return;

        var settings = mod.Settings.ToDictionary(kv => kv.Key,
            kv => (IReadOnlyList<string>)kv.Value.Split(", ", StringSplitOptions.RemoveEmptyEntries));
        var result = plugin.Penumbra.SetTemporaryModSettingsPlayer(mod.Directory, true, mod.Priority,
            settings, "Aetherfit (single-slot apply)", SingleSlotModKey);
        if (result != PenumbraApiEc.Success)
            Plugin.Log.Warning("Failed to apply associated mod {Mod} for single-slot apply: {Result}", mod.Directory, result);

        // Unlike a full design apply, Glamourer's single-slot IPC never triggers Penumbra to reload -
        // without this, a newly (de)activated mod's files don't actually show up on the character.
        plugin.Penumbra.RedrawLocalPlayer();
    }

    private void ApplyDesignCore(Guid id, List<Guid> beforeLayerIds, List<Guid> afterLayerIds, bool quiet = false,
        bool recordLastApplied = true, bool viaAutomation = false)
    {
        var name = plugin.Configuration.ResolveDesignName(id);
        if (!plugin.Configuration.CachedOutfits.TryGetValue(id, out var outfit))
        {
            Plugin.ChatGui.PrintError($"{Plugin.ChatPrefix}Failed to apply \"{name}\": design not found.");
            return;
        }

        if (!plugin.Configuration.IsProviderEnabled(outfit.Source))
        {
            Plugin.ChatGui.PrintError($"{Plugin.ChatPrefix}Failed to apply \"{name}\": its source is currently disabled in Aetherfit's settings.");
            return;
        }

        var provider = plugin.DesignProviders.FirstOrDefault(p => p.Source == outfit.Source);
        if (provider == null)
        {
            Plugin.ChatGui.PrintError($"{Plugin.ChatPrefix}Failed to apply \"{name}\": its source is no longer available.");
            return;
        }

        if (outfit.Source != DesignSource.SimpleGlamourSwitcher
            && plugin.Configuration.IsProviderEnabled(DesignSource.SimpleGlamourSwitcher))
        {
            plugin.SimpleGlamourSwitcher.ClearAllTemporaryModSettings();
            plugin.SimpleGlamourSwitcher.RevertCustomizePlusTemplates();
        }

        if (outfit.Source != DesignSource.Wardrobe && plugin.Configuration.IsProviderEnabled(DesignSource.Wardrobe))
            plugin.Wardrobe.ClearAllTemporaryModSettings();

        // A leftover single-slot mod association should never bleed into an unrelated full apply.
        plugin.Penumbra.RemoveAllTemporaryModSettingsPlayer(SingleSlotModKey);
        plugin.Penumbra.RemoveAllTemporaryModSettingsPlayer(DisableModKey);

        if (plugin.Configuration.ResetTemporarySettingsBeforeApply(outfit.Source))
        {
            plugin.Penumbra.RemoveAllTemporaryModSettingsPlayer(0);
            foreach (var key in GlamourerService.TemporarySettingsKeys)
                plugin.Penumbra.RemoveAllTemporaryModSettingsPlayer(key);
            plugin.Penumbra.RedrawLocalPlayer();
        }

        // Applied before the base so anything it doesn't explicitly manage survives underneath it.
        ApplyLayers(beforeLayerIds);

        if (plugin.Configuration.GetVariantInfo(id) is { InheritGear: true } variant
            && plugin.Configuration.CachedOutfits.TryGetValue(variant.ParentId, out var parentOutfit)
            && plugin.Configuration.IsProviderEnabled(parentOutfit.Source)
            && plugin.DesignProviders.FirstOrDefault(p => p.Source == parentOutfit.Source) is { } parentProvider)
        {
            // Applies the parent first so slots this variant doesn't manage survive underneath it - not
            // routed through ApplyLayer (Glamourer-only) and doesn't count toward RecordLastApplied/
            // RecordLastWorn, since only the variant's own apply below is the user's actual choice.
            parentProvider.Apply(parentOutfit.ProviderDesignId, parentOutfit.Name, null, quiet: true);
        }

        var layerNames = beforeLayerIds.Concat(afterLayerIds).Select(plugin.Configuration.ResolveDesignName).ToList();
        if (!provider.Apply(outfit.ProviderDesignId, name, layerNames, quiet))
            return;

        if (!quiet && plugin.GameData.DesignHasAnyIncompatibleItems(outfit))
            Plugin.ChatGui.PrintError($"{Plugin.ChatPrefix}\"{name}\" can only be partially applied on your current character.");

        ApplyLayers(afterLayerIds);

        // Only an active pick counts as "worn" - ReapplyLastWorn (restore) and Batch Screenshot (preview)
        // opt out via this flag, gating both last-worn and last-applied bookkeeping together.
        if (recordLastApplied)
        {
            // A design the user has opted out of automation worn-tracking still applies normally -
            // only its LastWornDesign/worn-count bookkeeping is skipped, and only when automation-driven.
            if (!viaAutomation || !plugin.Configuration.AutomationWornTrackingExcluded.Contains(id))
            {
                RecordLastWorn(id, beforeLayerIds, afterLayerIds);
                plugin.Configuration.RecordLastApplied(id, outfit);
            }
            if (!quiet)
                plugin.ShowToast(viaAutomation ? $"Automations: now wearing \"{name}\"" : $"Now wearing \"{name}\"", ToastCategory.Worn);
        }
    }

    // Applies each layer id (in order) via its provider's ApplyLayer IPC. Used for both the before- and
    // after-base layer passes - only the order relative to the base's own Apply call differs. Never bumps
    // a layer's own WornCount/last-applied - only the base design actually chosen counts as worn.
    private void ApplyLayers(List<Guid> layerIds)
    {
        if (layerIds.Count == 0)
            return;

        applyingLayer = true;
        try
        {
            foreach (var layerId in layerIds)
            {
                if (plugin.Configuration.CachedOutfits.TryGetValue(layerId, out var layerOutfit)
                    && plugin.DesignProviders.FirstOrDefault(p => p.Source == layerOutfit.Source) is { } layerProvider)
                    layerProvider.ApplyLayer(layerOutfit.ProviderDesignId);
            }
        }
        finally { applyingLayer = false; }
    }

    private void RecordLastWorn(Guid baseId, List<Guid> beforeLayerIds, List<Guid> afterLayerIds)
    {
        if (!Plugin.PlayerState.IsLoaded)
            return;

        var settings = plugin.Configuration.GetOrCreateLoginSettings(Plugin.PlayerState.ContentId);
        settings.LastWornDesign = baseId;
        settings.LastWornBeforeLayers = new List<Guid>(beforeLayerIds);
        settings.LastWornLayers = new List<Guid>(afterLayerIds);

        settings.RecentDesignHistory.Remove(baseId);
        settings.RecentDesignHistory.Insert(0, baseId);
        if (settings.RecentDesignHistory.Count > RecentHistoryCap)
            settings.RecentDesignHistory.RemoveRange(RecentHistoryCap, settings.RecentDesignHistory.Count - RecentHistoryCap);

        plugin.Configuration.Save();
    }

    public Guid PickRandomDesign(IReadOnlyList<Guid> candidates)
    {
        if (candidates.Count == 1)
            return candidates[0];

        var history = Plugin.PlayerState.IsLoaded
            && plugin.Configuration.CharacterLoginSettings.TryGetValue(Plugin.PlayerState.ContentId, out var settings)
            ? settings.RecentDesignHistory
            : new List<Guid>();

        // With a small pool a long history would suppress everything equally, so only let it reach back far enough to leave at least one full-weight candidate.
        var depth = Math.Min(history.Count, candidates.Count - 1);

        var pool = candidates;
        if (depth > 0)
        {
            var last = history[0];
            var filtered = candidates.Where(id => id != last).ToList();
            if (filtered.Count > 0)
                pool = filtered;
        }

        var weights = new double[pool.Count];
        double total = 0;
        for (var i = 0; i < pool.Count; i++)
        {
            var pos = history.IndexOf(pool[i]);
            var recentWeight = pos < 0 || pos >= depth ? 1.0 : (pos + 1.0) / (depth + 1.0);
            weights[i] = recentWeight * LongTermRecencyFactor(pool[i]);
            total += weights[i];
        }

        var roll = Random.Shared.NextDouble() * total;
        for (var i = 0; i < pool.Count; i++)
        {
            roll -= weights[i];
            if (roll < 0)
                return pool[i];
        }

        return pool[^1];
    }

    // Long-term "haven't worn this in a while" boost, layered on top of the short-term anti-repeat
    // weighting above. Capped so a design that's never been worn doesn't dominate every roll forever.
    private const double LongTermRecencyCapDays = 90.0;

    private double LongTermRecencyFactor(Guid id)
    {
        var days = plugin.Configuration.CachedOutfits.TryGetValue(id, out var outfit) && outfit.LastAppliedAt is { } lastWorn
            ? (DateTimeOffset.UtcNow - lastWorn).TotalDays
            : LongTermRecencyCapDays;

        return 1.0 + Math.Clamp(days, 0, LongTermRecencyCapDays) / LongTermRecencyCapDays;
    }

    public ApplyResult ReapplyLastWorn(bool quiet = false)
    {
        if (!Plugin.PlayerState.IsLoaded)
            return ApplyResult.Fail("Log in to a character first.");

        // An active persona takes priority over the plain last-worn record - reapplying it also restores
        // its own Penumbra collection/Customize+ profile/Honorific title and its Default Design (or the
        // current design + its own base layer, if it has none), not just bare gear+layers. Self-heals to
        // Default if the active persona was deleted (Configuration.GetActivePersona).
        if (plugin.Configuration.GetActivePersona(Plugin.PlayerState.ContentId) is { } activePersona)
        {
            var personaResult = plugin.PersonaApply.ActivatePersona(activePersona.Id);
            return personaResult.Error != null ? ApplyResult.Fail(personaResult.Error) : ApplyResult.Ok(activePersona.Id);
        }

        if (!plugin.Configuration.CharacterLoginSettings.TryGetValue(Plugin.PlayerState.ContentId, out var settings)
            || settings.LastWornDesign is not { } baseId)
            return ApplyResult.Fail("No previously worn design recorded for this character yet.");

        if (!plugin.Configuration.CachedOutfits.ContainsKey(baseId))
            return ApplyResult.Fail("Your previously worn design no longer exists in Glamourer — nothing reapplied.");

        List<Guid> FilterExisting(List<Guid> layers) => plugin.Configuration.EnableRandomLayers
            ? layers.Where(l => plugin.Configuration.CachedOutfits.ContainsKey(l)).ToList()
            : new List<Guid>();

        var beforeLayers = FilterExisting(settings.LastWornBeforeLayers);
        var afterLayers = FilterExisting(settings.LastWornLayers);

        var skipped = (settings.LastWornBeforeLayers.Count - beforeLayers.Count)
            + (settings.LastWornLayers.Count - afterLayers.Count);
        if (skipped > 0 && plugin.Configuration.EnableRandomLayers)
            Plugin.Log.Info($"Skipped {skipped} previously worn layer(s) that no longer exist in Glamourer.");

        ApplyDesignCore(baseId, beforeLayers, afterLayers, quiet, recordLastApplied: false);
        return ApplyResult.Ok(baseId);
    }

    // Walks the base design's layer slots for the given placement, top-down, picking one job-matching
    // design per slot (at random when the slot holds several). Returns the layers to apply, in order.
    private List<Guid> PickLayers(Guid baseId, bool isBefore)
    {
        var picks = new List<Guid>();
        if (!plugin.Configuration.EnableRandomLayers || !Plugin.PlayerState.IsLoaded)
            return picks;

        var jobId = Plugin.PlayerState.ClassJob.RowId;
        foreach (var slot in plugin.Configuration.GetLayerSlots(baseId).Where(s => s.IsBefore == isBefore))
        {
            var candidates = slot.Designs
                .Where(l => (l.AllJobs || l.Jobs.Contains(jobId)) && SupportsLayers(l.DesignId))
                .ToList();

            if (candidates.Count > 0)
                picks.Add(candidates[Random.Shared.Next(candidates.Count)].DesignId);
        }

        return picks;
    }

    // A design can only be picked as a layer if it still exists and its provider supports layering
    // (Glamourer only, for now - a source like Glamaholic has no equivalent apply-on-top mechanism).
    // Internal so DesignLayerResolutionService can reuse the same rule instead of duplicating it.
    internal bool SupportsLayers(Guid id)
        => plugin.Configuration.CachedOutfits.TryGetValue(id, out var outfit)
           && plugin.DesignProviders.FirstOrDefault(p => p.Source == outfit.Source) is { } provider
           && provider.Capabilities.HasFlag(DesignProviderCapabilities.Layers);

    public bool IsUsable(Guid id)
        => !plugin.Configuration.HiddenDesigns.Contains(id)
           && plugin.Configuration.CachedOutfits.TryGetValue(id, out var outfit)
           && plugin.Configuration.IsProviderEnabled(outfit.Source);

    // Automations assign specific designs deliberately - Hidden only matters for casual browsing/random
    // pick surfaces (ApplyRandomDesign, ApplyRandomByTags, etc.), not something you explicitly wired up.
    public bool IsUsableForAutomation(Guid id)
        => plugin.Configuration.CachedOutfits.TryGetValue(id, out var outfit)
           && plugin.Configuration.IsProviderEnabled(outfit.Source);

    public ApplyResult ApplyRandomDesign()
    {
        var ids = plugin.Configuration.CachedOutfits.Keys
            .Where(IsUsable)
            .ToList();
        if (ids.Count == 0)
            return Fail("No cached designs — open Aetherfit and click Refresh first.");

        var pick = PickRandomDesign(ids);
        ApplyDesignById(pick);
        return ApplyResult.Ok(pick);
    }

    // For the main window's active filters. Doesn't check IsUsable: the caller has already checked Hidden and
    // the design sources, and with the Hidden filter on, hidden designs are exactly what's wanted.
    internal ApplyResult ApplyRandomFrom(IEnumerable<Guid> filteredIds)
    {
        var ids = filteredIds
            .Where(plugin.Configuration.CachedOutfits.ContainsKey)
            .ToList();
        if (ids.Count == 0)
            return Fail("No designs to pick from with the current filters.");

        var pick = PickRandomDesign(ids);
        ApplyDesignById(pick);
        return ApplyResult.Ok(pick);
    }

    public ApplyResult ApplyRandomByTags(IReadOnlyCollection<string> tags, bool favouritesOnly = false)
    {
        if (tags.Count == 0)
            return Fail("No tags provided.");

        var matching = plugin.Configuration.CachedOutfits
            .Where(kv => IsUsable(kv.Key)
                         && (!favouritesOnly || plugin.Configuration.FavouriteDesigns.Contains(kv.Key))
                         && tags.All(t => TagMatching.AnyMatch(kv.Value.Tags, t)))
            .Select(kv => kv.Key)
            .ToList();

        if (matching.Count == 0)
            return Fail($"No {(favouritesOnly ? "favourite designs" : "designs")} match tags: {string.Join(", ", tags)}");

        var pick = PickRandomDesign(matching);
        ApplyDesignById(pick);
        return ApplyResult.Ok(pick);
    }

    // Exact (case-insensitive) match only, across every source - a name is expected to be typed or
    // pasted verbatim (see /aetherfit wear's mandatory quoting), so silently guessing at a partial
    // match would be more likely to wear the wrong thing than to help.
    public ApplyResult ApplyByName(string name)
    {
        name = name.Trim();
        if (name.Length == 0)
            return Fail("No design name provided.");

        var matches = plugin.Configuration.CachedOutfits
            .Where(kv => IsUsable(kv.Key) && string.Equals(kv.Value.Name, name, StringComparison.OrdinalIgnoreCase))
            .Select(kv => kv.Key)
            .ToList();

        if (matches.Count == 0)
            return Fail($"No design named \"{name}\" found.");

        if (matches.Count > 1)
            return Fail($"{matches.Count} designs are named \"{name}\" — can't tell which one you mean.");

        var pick = matches[0];
        ApplyDesignById(pick);
        return ApplyResult.Ok(pick);
    }

    public ApplyResult ApplyRandomFavourite(bool matchCurrentJob)
    {
        var favourites = plugin.Configuration.FavouriteDesigns
            .Where(IsUsable)
            .ToList();

        if (favourites.Count == 0)
            return Fail("No favourite designs yet — click the ☆ star on a design first.");

        if (matchCurrentJob)
        {
            if (!Plugin.PlayerState.IsLoaded)
                return Fail("Log in to a character first.");

            var jobId = Plugin.PlayerState.ClassJob.RowId;
            favourites = favourites
                .Where(id => plugin.Configuration.DesignJobAssociations.TryGetValue(id, out var jobs) && jobs.Contains(jobId))
                .ToList();

            if (favourites.Count == 0)
            {
                var jobName = plugin.GameData.ResolveJobName(jobId);
                return Fail($"No favourite designs associated with your current job ({jobName}).");
            }
        }

        var pick = PickRandomDesign(favourites);
        ApplyDesignById(pick);
        return ApplyResult.Ok(pick);
    }

    public ApplyResult ApplyRandomByCurrentJob()
    {
        if (!Plugin.PlayerState.IsLoaded)
            return Fail("Log in to a character first.");

        var jobId = Plugin.PlayerState.ClassJob.RowId;
        var matching = plugin.Configuration.DesignJobAssociations
            .Where(kv => kv.Value.Contains(jobId) && IsUsable(kv.Key))
            .Select(kv => kv.Key)
            .ToList();

        if (matching.Count == 0)
        {
            var jobName = plugin.GameData.ResolveJobName(jobId);
            return Fail($"No designs associated with your current job ({jobName}).");
        }

        var pick = PickRandomDesign(matching);
        ApplyDesignById(pick);
        return ApplyResult.Ok(pick);
    }

    // A new Glamourer design with the same JSON as sourceId, plus all of sourceId's Aetherfit metadata.
    public ApplyResult DuplicateDesign(Guid sourceId, string? newName = null)
    {
        if (!plugin.Configuration.CachedOutfits.TryGetValue(sourceId, out var source))
            return Fail("Design not found.");

        var json = plugin.Glamourer.GetDesignJObject(sourceId);
        if (json == null)
            return Fail("Couldn't read that design's data from Glamourer.");

        var (result, newId) = plugin.Glamourer.AddDesign(json, newName ?? $"{source.Name} (Copy)");
        if (result != GlamourerApiEc.Success)
            return Fail(result.ToString());

        DuplicateDesignMetadata(sourceId, newId);
        return ApplyResult.Ok(newId);
    }

    // The metadata half of DuplicateDesign, split out so the Eorzea Collection / design code importers
    // can reuse it after building their own merged Glamourer JSON instead of a plain clone.
    public void DuplicateDesignMetadata(Guid sourceId, Guid newId)
    {
        var config = plugin.Configuration;

        if (config.DesignMeta.TryGetValue(sourceId, out var meta))
        {
            config.DesignMeta[newId] = new LocalDesignMeta
            {
                Description = meta.Description,
                Tags = new List<string>(meta.Tags),
            };
        }

        if (config.FavouriteDesigns.Contains(sourceId))
            config.FavouriteDesigns.Add(newId);
        if (config.HiddenDesigns.Contains(sourceId))
            config.HiddenDesigns.Add(newId);

        if (plugin.ImageStorage.GetCoverPath(sourceId) is { } coverPath)
            plugin.ImageStorage.SetCover(newId, coverPath);

        foreach (var settings in config.CharacterLoginSettings.Values)
            foreach (var persona in settings.Personas)
                if (persona.AssignedDesignIds.Contains(sourceId))
                    persona.AssignedDesignIds.Add(newId);

        config.Save();
    }

    public void RevertAppearance()
    {
        plugin.Glamourer.Revert();
        plugin.Penumbra.RemoveAllTemporaryModSettingsPlayer(DisableModKey);
        if (plugin.Configuration.IsProviderEnabled(DesignSource.SimpleGlamourSwitcher))
        {
            plugin.SimpleGlamourSwitcher.ClearAllTemporaryModSettings();
            plugin.SimpleGlamourSwitcher.RevertCustomizePlusTemplates();
        }

        // A deliberate revert means "I want my real gear" — forget the last-worn record so LoginAction.ReapplyLast doesn't re-dress the character on the next login.
        if (Plugin.PlayerState.IsLoaded
            && plugin.Configuration.CharacterLoginSettings.TryGetValue(Plugin.PlayerState.ContentId, out var settings)
            && settings.LastWornDesign != null)
        {
            settings.LastWornDesign = null;
            settings.LastWornLayers.Clear();
            settings.LastWornBeforeLayers.Clear();
            plugin.Configuration.Save();
        }
    }
}
