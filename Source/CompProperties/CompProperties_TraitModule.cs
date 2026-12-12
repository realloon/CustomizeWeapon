using JetBrains.Annotations;
using System.Text;
using CWF.Extensions;

namespace CWF;

// ReSharper disable once InconsistentNaming
[UsedImplicitly]
public class CompProperties_TraitModule : CompProperties {
    private static StatCategoryDef WeaponModuleCategory =>
        field ??= DefDatabase<StatCategoryDef>.GetNamed("CWF_WeaponModule");

    public CompProperties_TraitModule() => compClass = typeof(CompTraitModule);

    public override IEnumerable<StatDrawEntry> SpecialDisplayStats(StatRequest req) {
        var ext = req.BuildableDef.GetModExtension<TraitModuleExtension>();
        if (ext == null || ext.weaponTraitDef.defName == Def.DefaultDefName
                        || ext.part.defName == Def.DefaultDefName) yield break;

        var traitDef = ext.weaponTraitDef;
        var part = ext.part;

        var sb = new StringBuilder();
        var effect = traitDef.GetTraitEffect();

        if (effect.Length > 0) {
            sb.AppendLine("CWF_ModuleEffectsDesc".Translate(traitDef.Named("MODULE")) + ":");
            sb.AppendLine();
            sb.AppendLine(effect);
        }

        yield return new StatDrawEntry(
            WeaponModuleCategory,
            "CWF_ModuleEffects".Translate(),
            traitDef.LabelCap,
            sb.ToString().TrimEndNewlines(),
            1000
        );

        yield return new StatDrawEntry(
            WeaponModuleCategory,
            "CWF_PartOf".Translate(),
            part.LabelCap,
            "CWF_PartOf".Translate() + ": " + part.LabelCap,
            999
        );

        yield return new StatDrawEntry(
            WeaponModuleCategory,
            "CWF_Rarity".Translate(),
            ((ThingDef)req.BuildableDef).GetRarityLabel(),
            "CWF_RarityDesc".Translate(),
            998
        );
    }
}