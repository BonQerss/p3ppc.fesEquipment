using p3ppc.fesEquipment.Template.Configuration;
using System.ComponentModel;
using System.ComponentModel.DataAnnotations;

namespace p3ppc.fesEquipment.Configuration;

public class Config : Configurable<Config>
{
    [Display(Order = 0)]
    [Category("General")]
    [DisplayName("Debug Logging")]
    [Description("Writes detailed equipment tracking diagnostics to the Reloaded II log.")]
    [DefaultValue(false)]
    public bool DebugEnabled { get; set; } = false;

    [Display(Order = 1)]
    [Category("Equipment")]
    [DisplayName("Roll FES Effects")]
    [Description("New copies of equipment roll a bonus effect from the original FES tables. When off, new copies keep the item's normal Portable effect; copies already rolled keep theirs.")]
    [DefaultValue(true)]
    public bool RollEffects { get; set; } = true;

    [Display(Order = 2)]
    [Category("Equipment")]
    [DisplayName("Restore Changed FES Effects")]
    [Description("Weapons whose FES effect Portable changed or removed get it back. Gae Bolg, Mjolnir and Sabazios strengthen Wind, Elec and Ice attacks like the Boost skills instead of evading them, Da Xia Long Que and Friuli Spear give +40 SP, Zanbatou adds Rage and Siren's Song's Panic odds go back to medium. Applies to copies you already own.")]
    [DefaultValue(false)]
    public bool RestoreChangedEffects { get; set; } = false;

    [Display(Order = 3)]
    [Category("Equipment")]
    [DisplayName("Remove Portable-Only Effects")]
    [Description("Equipment that had no effect in FES loses the one Portable gave it, like the Steel Pipe's Panic, the Bus Stop Sign's Distress, the summer and winter outfits' HP and SP, and the Health Sandals' stats. 41 items in all. Applies to copies you already own.")]
    [DefaultValue(false)]
    public bool RemovePortableEffects { get; set; } = false;

    [Display(Order = 4)]
    [Category("Equipment")]
    [DisplayName("FES Laevateinn Flames")]
    [Description("Laevateinn burns with its fire effect from FES, in battle and in Tartarus. Takes effect after restarting the game.")]
    [DefaultValue(true)]
    public bool LaevateinnFlames { get; set; } = true;

    [Display(Order = 5)]
    [Category("Equipment")]
    [DisplayName("Log Rolled Effects")]
    [Description("Writes a line to the Reloaded II log whenever a copy rolls an effect or an equipped copy changes.")]
    [DefaultValue(true)]
    public bool LogRolls { get; set; } = true;
}

public class ConfiguratorMixin : ConfiguratorMixinBase
{
}
