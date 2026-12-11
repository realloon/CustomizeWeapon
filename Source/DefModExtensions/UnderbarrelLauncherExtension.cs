using JetBrains.Annotations;

// ReSharper disable InconsistentNaming

namespace CWF;

[UsedImplicitly]
public class UnderbarrelLauncherExtension : DefModExtension {
    [UsedImplicitly] public List<CompProperties_EquippableAbilityReloadable> ammoOptions = [];

    public override IEnumerable<string> ConfigErrors() {
        var seenAbilities = new HashSet<AbilityDef>();

        foreach (var option in ammoOptions) {
            if (option.abilityDef == null) {
                yield return "ammoOptions contains an entry without abilityDef.";
                continue;
            }

            if (!seenAbilities.Add(option.abilityDef)) {
                yield return $"ammoOptions contains duplicate abilityDef '{option.abilityDef.defName}'.";
            }
        }
    }
}