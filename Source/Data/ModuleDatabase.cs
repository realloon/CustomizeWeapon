using System.Collections.Frozen;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using CWF.Extensions;

namespace CWF;

public static class ModuleDatabase {
    private static FrozenDictionary<WeaponTraitDef, PartDef> _traitToPart =
        FrozenDictionary<WeaponTraitDef, PartDef>.Empty;

    private static FrozenDictionary<WeaponTraitDef, ThingDef> _traitToModule =
        FrozenDictionary<WeaponTraitDef, ThingDef>.Empty;

    private static FrozenDictionary<PartDef, ThingDef[]> _modulesByPart = FrozenDictionary<PartDef, ThingDef[]>.Empty;

    public static IEnumerable<ThingDef> AllModuleDefs => _traitToModule.Values;

    internal static IEnumerable<ThingDef> GetCompatibleModules(ThingDef weaponDef, PartDef part) {
        if (!_modulesByPart.TryGetValue(part, out var modules)) yield break;

        foreach (var moduleDef in modules) {
            if (moduleDef.IsCompatibleWith(weaponDef)) {
                yield return moduleDef;
            }
        }
    }

    internal static void BuildCacheAndInject() {
        var traitToPart = new Dictionary<WeaponTraitDef, PartDef>();
        var traitToModule = new Dictionary<WeaponTraitDef, ThingDef>();
        var weaponsByTag = new Dictionary<string, List<ThingDef>>();

        foreach (var thingDef in DefDatabase<ThingDef>.AllDefs) {
            // fill weapon caches
            if (thingDef.IsWeapon && !thingDef.weaponTags.NullOrEmpty() && thingDef.race == null &&
                !thingDef.IsCorpse) {
                foreach (var tag in thingDef.weaponTags) {
                    ref var weapons = ref CollectionsMarshal.GetValueRefOrAddDefault(weaponsByTag, tag, out var exists);
                    if (!exists) weapons = [];
                    weapons!.Add(thingDef);
                }
            }

            var ext = thingDef.GetModExtension<TraitModuleExtension>();
            if (ext == null) continue;

            if (ext.weaponTraitDef.defName == Def.DefaultDefName || ext.part.defName == Def.DefaultDefName) {
                Log.Error(
                    $"[CWF] Module '{thingDef.defName}' has an invalid {nameof(TraitModuleExtension)}."); // todo: fixme
                continue;
            }

            // fill trait caches
            if (traitToPart.ContainsKey(ext.weaponTraitDef)) {
                Log.Warning(
                    $"[CWF] Cache building warning: WeaponTraitDef '{ext.weaponTraitDef.defName}' is defined by multiple TraitModules. " +
                    $"The one in '{thingDef.defName}' will overwrite previous entries. This may cause unpredictable behavior when uninstalling parts.");
            }

            traitToPart[ext.weaponTraitDef] = ext.part;
            traitToModule[ext.weaponTraitDef] = thingDef;
        }

        _traitToPart = traitToPart.ToFrozenDictionary();
        _traitToModule = traitToModule.ToFrozenDictionary();
        _modulesByPart = traitToModule.Values
            .GroupBy(moduleDef => moduleDef.TraitModule().part)
            .ToFrozenDictionary(group => group.Key, group => group.ToArray());

        foreach (var (traitDef, moduleDef) in _traitToModule) {
            // inject description
            moduleDef.description = traitDef.description;

            // inject hyperlinks
            foreach (var weaponDef in GetCompatibleWeaponDefsFor(moduleDef, weaponsByTag)) {
                moduleDef.descriptionHyperlinks ??= [];
                if (moduleDef.descriptionHyperlinks.Any(h => h.def == weaponDef)) continue;

                moduleDef.descriptionHyperlinks.Add(new DefHyperlink(weaponDef));
            }
        }
    }

    extension(WeaponTraitDef traitDef) {
        internal bool TryGetPart([NotNullWhen(true)] out PartDef? part) =>
            _traitToPart.TryGetValue(traitDef, out part);

        internal bool TryGetModuleDef([NotNullWhen(true)] out ThingDef? moduleDef) =>
            _traitToModule.TryGetValue(traitDef, out moduleDef);
    }

    private static IEnumerable<ThingDef> GetCompatibleWeaponDefsFor(ThingDef moduleDef,
        Dictionary<string, List<ThingDef>> weaponsByTag) {
        var ext = moduleDef.TraitModule();
        var candidates = new HashSet<ThingDef>(ext.requiredWeaponDefs);

        foreach (var tag in ext.requiredWeaponTags) {
            if (weaponsByTag.TryGetValue(tag, out var weapons)) {
                candidates.UnionWith(weapons);
            }
        }

        return candidates.Where(moduleDef.IsCompatibleWith);
    }
}