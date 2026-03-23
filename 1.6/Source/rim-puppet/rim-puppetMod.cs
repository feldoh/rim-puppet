using Verse;
using UnityEngine;
using HarmonyLib;

namespace rim_puppet;

public class RimPuppetMod : Mod
{
    public static Settings settings;

    public RimPuppetMod(ModContentPack content) : base(content)
    {
        settings = GetSettings<Settings>();
#if DEBUG
        Harmony.DEBUG = true;
#endif
        Harmony harmony = new Harmony("taggerung.rimworld.rim-puppet.main");
        harmony.PatchAll();

        PuppetServer.Start(harmony);

        // Defer GameObject creation until Unity scene is ready (after long event)
        LongEventHandler.ExecuteWhenFinished(() =>
        {
            var go = new GameObject("RimPuppetUpdater");
            UnityEngine.Object.DontDestroyOnLoad(go);
            go.AddComponent<PuppetUpdater>();
            ModLog.Log("PuppetUpdater attached.");
        });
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
