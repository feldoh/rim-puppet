using Verse;
using UnityEngine;
using HarmonyLib;

namespace rim-puppet;

public class rim-puppetMod : Mod
{
    public static Settings settings;

    public rim-puppetMod(ModContentPack content) : base(content)
    {

        // initialize settings
        settings = GetSettings<Settings>();
#if DEBUG
        Harmony.DEBUG = true;
#endif
        Harmony harmony = new Harmony("taggerung.rimworld.rim-puppet.main");	
        harmony.PatchAll();
    }

    public override void DoSettingsWindowContents(Rect inRect)
    {
        base.DoSettingsWindowContents(inRect);
        settings.DoWindowContents(inRect);
    }

    public override string SettingsCategory()
    {
        return "rim-puppet_SettingsCategory".Translate();
    }
}
