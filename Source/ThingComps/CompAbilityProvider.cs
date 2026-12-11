using System.Diagnostics.CodeAnalysis;
using HarmonyLib;
using JetBrains.Annotations;
using RimWorld.Utility;
using UnityEngine;
using Verse.Sound;

namespace CWF;

public class CompAbilityProvider : ThingComp {
    private static readonly AccessTools.FieldRef<Ability, bool> InCooldownRef =
        AccessTools.FieldRefAccess<Ability, bool>("inCooldown");

    private static readonly AccessTools.FieldRef<Ability, int> CooldownEndTickRef =
        AccessTools.FieldRefAccess<Ability, int>("cooldownEndTick");

    private static readonly AccessTools.FieldRef<Ability, int> CooldownDurationRef =
        AccessTools.FieldRefAccess<Ability, int>("cooldownDuration");

    private readonly Dictionary<AbilityDef, ReloadableAbility> _activeAbilities = [];
    private readonly Dictionary<AbilityDef, AbilityState> _savedStates = [];
    private List<CompProperties_EquippableAbilityReloadable> _baseAbilityProps = [];
    private List<CompProperties_EquippableAbilityReloadable> _launcherOptions = [];
    private AbilityDef? _selectedLauncherAbility;
    private CompProperties_EquippableAbilityReloadable? _selectedLauncherOption;

    private Pawn? CurrentHolder => parent.ParentHolder is Pawn_EquipmentTracker equipmentTracker
        ? equipmentTracker.pawn
        : null;

    private static Pawn_AbilityTracker AbilityTrackerFor(Pawn pawn) =>
        pawn.abilities ??= new Pawn_AbilityTracker(pawn);

    public Dictionary<AbilityDef, ReloadableAbility>.ValueCollection Reloadables => _activeAbilities.Values;

    public void SyncFromTraits(IEnumerable<WeaponTraitDef> traits, bool isPostLoad) {
        var baseProps = new List<CompProperties_EquippableAbilityReloadable>();
        var launcherOptions = new List<CompProperties_EquippableAbilityReloadable>();

        foreach (var trait in traits) {
            if (trait.abilityProps != null) {
                baseProps.Add(trait.abilityProps);
            }

            if (trait.GetModExtension<UnderbarrelLauncherExtension>() is { ammoOptions.Count: > 0 } launcherExt) {
                launcherOptions.AddRange(launcherExt.ammoOptions);
            }
        }

        _baseAbilityProps = baseProps;
        _launcherOptions = launcherOptions;
        _selectedLauncherOption =
            _selectedLauncherAbility != null ? FindLauncherOption(_selectedLauncherAbility) : null;
        if (_selectedLauncherOption == null) {
            _selectedLauncherAbility = null;
        }

        Reconcile(isPostLoad);
    }

    public void SelectLauncherAmmo(AbilityDef? abilityDef) {
        if (_selectedLauncherAbility == abilityDef) return;

        var option = abilityDef != null ? FindLauncherOption(abilityDef) : null;
        if (abilityDef != null && option == null) return;

        _selectedLauncherAbility = abilityDef;
        _selectedLauncherOption = option;
        Reconcile(isPostLoad: false);
    }

    public IEnumerable<Gizmo> CompGetEquippedGizmosExtra(Pawn owner) {
        if (owner.Faction != Faction.OfPlayer || !owner.Drafted || _launcherOptions.Count == 0) yield break;

        var selectedOption = _selectedLauncherOption;
        var icon = selectedOption?.abilityDef.uiIcon ?? _launcherOptions[0].abilityDef.uiIcon;

        yield return new Command_Action {
            defaultLabel = selectedOption != null
                ? "CWF_LauncherAmmoSwitch".Translate()
                : "CWF_LauncherAmmoSelect".Translate(),
            icon = icon,
            defaultIconColor = selectedOption == null ? Color.gray : Color.white,
            Order = 0.1f,
            action = OpenLauncherAmmoMenu
        };
    }

    public override void Notify_Equipped(Pawn pawn) {
        base.Notify_Equipped(pawn);
        if (_activeAbilities.Count == 0) return;

        var tracker = AbilityTrackerFor(pawn);
        foreach (var entry in _activeAbilities.Values) {
            Attach(entry, pawn, tracker, isPostLoad: false);
        }
    }

    public override void Notify_Unequipped(Pawn pawn) {
        base.Notify_Unequipped(pawn);
        if (_activeAbilities.Count == 0) return;

        var tracker = AbilityTrackerFor(pawn);
        foreach (var entry in _activeAbilities.Values) {
            Detach(entry, tracker);
        }
    }

    public override void PostExposeData() {
        base.PostExposeData();

        List<AbilityState>? serializedStates = null;
        if (Scribe.mode == LoadSaveMode.Saving) {
            CaptureLiveStates();
            serializedStates = [.. _savedStates.Values];
        }

        Scribe_Defs.Look(ref _selectedLauncherAbility, "selectedLauncherAbility");
        if (Scribe.mode is LoadSaveMode.Saving or LoadSaveMode.LoadingVars) {
            Scribe_Collections.Look(ref serializedStates, "abilityStates", LookMode.Deep);
        }

        if (Scribe.mode == LoadSaveMode.LoadingVars) {
            _activeAbilities.Clear();
            _savedStates.Clear();
            _selectedLauncherOption = null;

            if (serializedStates == null) return;

            foreach (var state in serializedStates) {
                if (state.AbilityDef != null) {
                    _savedStates[state.AbilityDef] = state;
                }
            }
        }
    }

    public bool IsEquippedBy(Pawn pawn) => CurrentHolder == pawn;

    public IEnumerable<ReloadableAbility> GetReloadablesNeeding(ThingDef resourceDef, bool allowForcedReload) {
        if (_activeAbilities.Count == 0) yield break;

        foreach (var reloadable in _activeAbilities.Values) {
            if (reloadable.AmmoDef == resourceDef && reloadable.NeedsReload(allowForcedReload)) {
                yield return reloadable;
            }
        }
    }

    public bool TryGetReloadable(AbilityDef abilityDef, [NotNullWhen(true)] out ReloadableAbility? reloadable) {
        if (_activeAbilities.TryGetValue(abilityDef, out reloadable) && reloadable.IsLive) {
            return true;
        }

        reloadable = null;
        return false;
    }

    private void Reconcile(bool isPostLoad) {
        var desired = BuildDesiredAbilities();
        var holder = CurrentHolder;
        var tracker = holder != null ? AbilityTrackerFor(holder) : null;

        if (_activeAbilities.Count > 0) {
            List<AbilityDef>? toRemove = null;
            foreach (var abilityDef in _activeAbilities.Keys) {
                if (!desired.ContainsKey(abilityDef)) {
                    (toRemove ??= []).Add(abilityDef);
                }
            }

            if (toRemove != null) {
                foreach (var abilityDef in toRemove) {
                    var entry = _activeAbilities[abilityDef];
                    var remainingCharges = GetRemainingCharges(entry);

                    if (!isPostLoad && remainingCharges > 0) {
                        RefundLoadedAmmo(entry.Props, remainingCharges, holder);
                    }

                    if (tracker != null && entry.LiveAbility != null) {
                        tracker.RemoveAbility(abilityDef);
                        entry.LiveAbility = null;
                    }

                    _savedStates.Remove(abilityDef);
                    _activeAbilities.Remove(abilityDef);
                }
            }
        }

        if (_savedStates.Count > 0) {
            List<AbilityDef>? staleStates = null;
            foreach (var abilityDef in _savedStates.Keys) {
                if (!desired.ContainsKey(abilityDef)) {
                    (staleStates ??= []).Add(abilityDef);
                }
            }

            if (staleStates != null) {
                foreach (var abilityDef in staleStates) {
                    _savedStates.Remove(abilityDef);
                }
            }
        }

        foreach (var (abilityDef, abilityProps) in desired) {
            if (_activeAbilities.TryGetValue(abilityDef, out var existing)) {
                existing.Props = abilityProps;
                if (existing.LiveAbility != null) {
                    ApplyProps(existing.LiveAbility, abilityProps);
                } else if (holder != null && tracker != null) {
                    Attach(existing, holder, tracker, isPostLoad);
                }

                continue;
            }

            var entry = new ReloadableAbility(this, abilityProps);
            _activeAbilities[abilityDef] = entry;

            if (holder != null && tracker != null) {
                Attach(entry, holder, tracker, isPostLoad);
            }
        }
    }

    private Dictionary<AbilityDef, CompProperties_EquippableAbilityReloadable> BuildDesiredAbilities() {
        var desired =
            new Dictionary<AbilityDef, CompProperties_EquippableAbilityReloadable>(_baseAbilityProps.Count + 1);

        foreach (var abilityProps in _baseAbilityProps) {
            desired.TryAdd(abilityProps.abilityDef, abilityProps);
        }

        if (_selectedLauncherOption != null) {
            desired.TryAdd(_selectedLauncherOption.abilityDef, _selectedLauncherOption);
        }

        return desired;
    }

    private void Attach(ReloadableAbility entry, Pawn holder, Pawn_AbilityTracker tracker, bool isPostLoad) {
        var abilityDef = entry.AbilityDef;
        var existingAbility = tracker.GetAbility(abilityDef);

        if (existingAbility != null) {
            if (!isPostLoad) {
                Log.Error(
                    $"[CWF] {parent.def.defName} cannot manage ability '{abilityDef.defName}' on {holder.LabelShortCap} " +
                    "because the pawn already has the same AbilityDef from another source.");
                return;
            }

            entry.LiveAbility = existingAbility;
            ApplyProps(existingAbility, entry.Props);
            if (_savedStates.TryGetValue(abilityDef, out var loadedState)) {
                ApplyStoredState(existingAbility, loadedState);
            }

            return;
        }

        tracker.GainAbility(abilityDef);
        var ability = tracker.GetAbility(abilityDef);
        if (ability == null) return;

        entry.LiveAbility = ability;
        ApplyProps(ability, entry.Props);

        if (_savedStates.TryGetValue(abilityDef, out var restoredState)) {
            ApplyStoredState(ability, restoredState);
            return;
        }

        ability.RemainingCharges = entry.Props.ammoDef != null ? 0 : ability.maxCharges;
    }

    private void Detach(ReloadableAbility entry, Pawn_AbilityTracker tracker) {
        if (entry.LiveAbility == null) return;

        _savedStates[entry.AbilityDef] = new AbilityState(entry.LiveAbility);
        tracker.RemoveAbility(entry.AbilityDef);
        entry.LiveAbility = null;
    }

    private void CaptureLiveStates() {
        foreach (var entry in _activeAbilities.Values) {
            if (entry.LiveAbility != null) {
                _savedStates[entry.AbilityDef] = new AbilityState(entry.LiveAbility);
            }
        }
    }

    private int GetRemainingCharges(ReloadableAbility entry) {
        if (entry.LiveAbility != null) return entry.LiveAbility.RemainingCharges;

        return _savedStates.TryGetValue(entry.AbilityDef, out var state) ? state.RemainingCharges : 0;
    }

    private CompProperties_EquippableAbilityReloadable? FindLauncherOption(AbilityDef abilityDef) {
        foreach (var option in _launcherOptions) {
            if (option.abilityDef == abilityDef) return option;
        }

        return null;
    }

    private void RefundLoadedAmmo(CompProperties_EquippableAbilityReloadable abilityProps, int remainingCharges,
        Pawn? holder) {
        if (abilityProps.ammoDef == null || abilityProps.ammoCountPerCharge <= 0) return;

        var map = holder?.MapHeld ?? parent.MapHeld;
        var dropPosition = holder?.MapHeld != null ? holder.PositionHeld : parent.PositionHeld;
        if (map == null && holder?.inventory?.innerContainer == null) return;

        var totalToRefund = remainingCharges * abilityProps.ammoCountPerCharge;
        while (totalToRefund > 0) {
            var stack = ThingMaker.MakeThing(abilityProps.ammoDef);
            stack.stackCount = Math.Min(totalToRefund, abilityProps.ammoDef.stackLimit);
            totalToRefund -= stack.stackCount;

            if (map != null) {
                GenPlace.TryPlaceThing(stack, dropPosition, map, ThingPlaceMode.Near);
            } else if (holder?.inventory?.innerContainer == null || !holder.inventory.innerContainer.TryAdd(stack)) {
                stack.Destroy();
            }
        }
    }

    private void OpenLauncherAmmoMenu() {
        var options = new List<FloatMenuOption>(_launcherOptions.Count);

        foreach (var option in _launcherOptions) {
            var isSelected = option.abilityDef == _selectedLauncherAbility;
            var ammoLabel = option.ammoDef?.LabelCap.ToString() ?? string.Empty;
            var label = "CWF_LauncherAmmoOption".Translate(
                option.abilityDef.LabelCap.Named("ABILITY"),
                ammoLabel.Named("AMMO"),
                option.ammoCountPerCharge.Named("COUNT"));

            var targetAbilityDef = option.abilityDef;
            options.Add(new FloatMenuOption(
                label,
                isSelected ? null : () => SelectLauncherAmmo(targetAbilityDef),
                option.abilityDef.uiIcon,
                Color.white));
        }

        Find.WindowStack.Add(new FloatMenu(options));
    }

    private static void ApplyProps(Ability ability, CompProperties_EquippableAbilityReloadable abilityProps) {
        ability.maxCharges = abilityProps.maxCharges;
        if (ability.RemainingCharges > ability.maxCharges) {
            ability.RemainingCharges = ability.maxCharges;
        }
    }

    private static void ApplyStoredState(Ability ability, AbilityState storedState) {
        ability.RemainingCharges = Mathf.Clamp(storedState.RemainingCharges, 0, ability.maxCharges);

        var hasCooldown = storedState.CooldownTicksRemaining > 0;
        InCooldownRef(ability) = hasCooldown;
        CooldownEndTickRef(ability) = hasCooldown ? GenTicks.TicksGame + storedState.CooldownTicksRemaining : 0;
        CooldownDurationRef(ability) = hasCooldown ? storedState.CooldownTicksTotal : 0;
    }
}

public sealed class ReloadableAbility(
    CompAbilityProvider provider,
    CompProperties_EquippableAbilityReloadable props) : IReloadableComp {
    internal CompProperties_EquippableAbilityReloadable Props { get; set; } = props;
    internal Ability? LiveAbility { get; set; }

    internal bool IsLive => LiveAbility is { UsesCharges: true };

    public AbilityDef AbilityDef => Props.abilityDef;
    public string AbilityLabel => Props.abilityDef.LabelCap;
    public Thing ReloadableThing => provider.parent;
    public ThingDef? AmmoDef => IsLive ? Props.ammoDef : null;
    public int BaseReloadTicks => Props.baseReloadTicks;
    public int RemainingCharges => LiveAbility?.RemainingCharges ?? 0;
    public int MaxCharges => LiveAbility?.maxCharges ?? Props.maxCharges;
    public string LabelRemaining => $"{RemainingCharges} / {MaxCharges}";

    public bool CanBeUsed(out string reason) {
        if (!IsLive) {
            reason = null!;
            return false;
        }

        if (LiveAbility!.RemainingCharges > 0) {
            reason = null!;
            return true;
        }

        reason = DisabledReason(MinAmmoNeeded(false), MaxAmmoNeeded(false));
        return false;
    }

    public bool NeedsReload(bool allowForceReload) {
        if (!IsLive) return false;

        return allowForceReload
            ? LiveAbility!.RemainingCharges < LiveAbility.maxCharges
            : LiveAbility!.RemainingCharges <= 0;
    }

    public int MinAmmoNeeded(bool allowForcedReload) =>
        NeedsReload(allowForcedReload) ? Props.ammoCountPerCharge : 0;

    public int MaxAmmoNeeded(bool allowForcedReload) =>
        NeedsReload(allowForcedReload)
            ? (LiveAbility!.maxCharges - LiveAbility.RemainingCharges) * Props.ammoCountPerCharge
            : 0;

    public int MaxAmmoAmount() =>
        IsLive ? LiveAbility!.maxCharges * Props.ammoCountPerCharge : 0;

    public void ReloadFrom(Thing ammo) {
        if (!IsLive) return;

        var ability = LiveAbility!;
        if (Props.ammoDef != ammo.def || ability.RemainingCharges >= ability.maxCharges) return;

        var resourceCountPerCharge = Props.ammoCountPerCharge;
        if (resourceCountPerCharge <= 0) return;

        var chargesToRefill = ability.maxCharges - ability.RemainingCharges;
        var resourceToConsume = Mathf.Min(ammo.stackCount, chargesToRefill * resourceCountPerCharge);
        var chargesGained = resourceToConsume / resourceCountPerCharge;
        if (chargesGained <= 0) return;

        ammo.SplitOff(chargesGained * resourceCountPerCharge).Destroy();
        ability.RemainingCharges += chargesGained;
        Props.soundReload?.PlayOneShot(new TargetInfo(ReloadableThing.PositionHeld, ReloadableThing.MapHeld));
    }

    public string DisabledReason(int minNeeded, int maxNeeded) {
        var resourceDef = Props.ammoDef;
        if (resourceDef == null) {
            return "CommandReload_NoCharges".Translate(Props.ChargeNounArgument);
        }

        var countLabel = minNeeded == maxNeeded ? minNeeded.ToString() : $"{minNeeded}-{maxNeeded}";
        return "CommandReload_NoAmmo".Translate(Props.ChargeNounArgument, resourceDef.Named("AMMO"),
            countLabel.Named("COUNT"));
    }
}

public class AbilityState : IExposable {
    public AbilityDef? AbilityDef;
    public int RemainingCharges;
    public int CooldownTicksRemaining;
    public int CooldownTicksTotal;

    [UsedImplicitly]
    public AbilityState() {
    }

    public AbilityState(Ability ability) {
        AbilityDef = ability.def;
        RemainingCharges = ability.RemainingCharges;
        CooldownTicksRemaining = ability.CooldownTicksRemaining;
        CooldownTicksTotal = ability.CooldownTicksTotal;
    }

    public void ExposeData() {
        Scribe_Defs.Look(ref AbilityDef, "abilityDef");
        Scribe_Values.Look(ref RemainingCharges, "remainingCharges", -1);
        Scribe_Values.Look(ref CooldownTicksRemaining, "cooldownTicksRemaining");
        Scribe_Values.Look(ref CooldownTicksTotal, "cooldownTicksTotal");
    }
}