using System.Collections.Generic;
using HarmonyLib;
using ModLoader;
using UnityEngine;

namespace WorldBuildMod
{
    public sealed class Entry : Mod
    {
        public override string ModNameID => "worldbuild";
        public override string DisplayName => "World Build";
        public override string Author => "WorldBuild";
        public override string Description => "世界内实时建造模式（原版 UGUI + UITools）：在飞行/地表界面直接呼出原版风格蓝图网格与零件栏，支持拖拽拼装、连接面吸附、网格对齐、蓝图直接导入/保存，并实时生成可驾驶航天器或拼接到现有飞船。";
        public override string ModVersion => "v1.2.1";
        public override string MinimumGameVersionNecessary => "1.6.00.18";

        public override Dictionary<string, string> Dependencies => new Dictionary<string, string>
        {
            { "UITools", "1.1.6" }
        };

        public static Entry Instance { get; private set; }

        public override void Load()
        {
            Instance = this;
            Log.Init(ModFolder);
            Log.Info("WorldBuild loading, folder=" + ModFolder);

            var harmony = new Harmony("sfs.worldbuild.mod");
            harmony.PatchAll(typeof(Entry).Assembly);
            Log.Info("Harmony PatchAll ok");

            var host = new GameObject("WorldBuild_Host");
            Object.DontDestroyOnLoad(host);
            host.AddComponent<WorldBuildController>();
            Log.Info("WorldBuild loaded v1.2.1 (Native SFS UGUI + UITools + Blueprints)");
        }
    }
}
