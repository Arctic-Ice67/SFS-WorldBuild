using System;
using System.Collections.Generic;
using SFS;
using SFS.Builds;
using SFS.Core;
using SFS.IO;
using SFS.Input;
using SFS.Translations;
using SFS.UI;
using SFS.WorldBase;
using UnityEngine;

namespace WorldBuildMod
{
    /// <summary>
    /// Native SFS I_SavingBase implementation active while WorldBuild mode is open.
    /// Allows the native top-left Save/Load buttons (and our BP button) to open the vanilla
    /// Blueprints menu, loading/importing blueprints directly onto the World Build Grid
    /// and saving in-world constructions as standard SFS blueprints.
    /// </summary>
    internal sealed class WorldBlueprintSaving : I_SavingBase
    {
        private readonly WorldBuildController _controller;

        public WorldBlueprintSaving(WorldBuildController controller)
        {
            _controller = controller;
        }

        string I_SavingBase.Title => Loc.main.Blueprints_Menu_Title;

        string I_SavingBase.LoadButtonText => Loc.main.Load;

        ImportAvailability I_SavingBase.GetImportAvailability()
        {
            return ImportAvailability.ButtonEnabled;
        }

        bool I_SavingBase.CanSave(I_MsgLogger logger)
        {
            if (_controller != null && _controller.Session != null && _controller.Session.CanCreateBlueprint())
                return true;
            logger.Log(Loc.main.Cannot_Save_Empty_Build);
            return false;
        }

        void I_SavingBase.Save(string name)
        {
            name = PathUtility.MakeUsable(name, Loc.main.Unnamed_Blueprint);
            if (GetBlueprintsList().GetOrder().ConvertAll(a => a.ToLowerInvariant()).Contains(name.ToLowerInvariant()))
            {
                MenuGenerator.AskOverwrite(
                    () => Loc.main.File_Already_Exists.InjectField(Loc.main.Blueprint, "filetype", formatCapitalization: true),
                    () => Loc.main.Overwrite_File.InjectField(Loc.main.Blueprint, "filetype", formatCapitalization: true),
                    () => Loc.main.New_File.InjectField(Loc.main.Blueprint, "filetype", formatCapitalization: true),
                    () => DoSave(name),
                    () => DoSave(PathUtility.AutoNameExisting(name, GetBlueprintsList())));
            }
            else
            {
                DoSave(name);
            }
        }

        private void DoSave(string blueprintName)
        {
            if (_controller == null || _controller.Session == null) return;
            Blueprint blueprint = _controller.Session.CreateBlueprintForSave();
            if (blueprint == null)
            {
                MsgDrawer.main.Log(Loc.main.Cannot_Save_Empty_Build);
                return;
            }

            string version = Application.version;
            IFolder path = GetPath(blueprintName);
            SavingCache.SaveAsync(() => Blueprint.Save(path, blueprint, version));
            ScreenManager.main.CloseStack();
            MsgDrawer.main.Log(Loc.main.Saving_In_Progress);
            Log.Info("Saved world build blueprint: " + blueprintName + " (" + (blueprint.parts != null ? blueprint.parts.Length : 0) + " parts)");
        }

        void I_SavingBase.Load(string name)
        {
            LoadBlueprint(name, bp =>
            {
                if (_controller != null)
                    _controller.OnBlueprintLoaded(bp, clearExisting: true);
            });
        }

        void I_SavingBase.Import(string name)
        {
            LoadBlueprint(name, bp =>
            {
                if (_controller != null)
                    _controller.OnBlueprintLoaded(bp, clearExisting: false);
            });
        }

        private static void LoadBlueprint(string name, Action<Blueprint> onLoaded)
        {
            MsgCollector log = new MsgCollector();
            if (Blueprint.TryLoad(GetPath(name), log, out Blueprint blueprint))
            {
                onLoaded(blueprint);
                return;
            }
            ActionQueue.main.QueueMenu(Menu.read.Create(() => log.msg.ToString()));
        }

        void I_SavingBase.Rename(string oldName, string newName)
        {
            if (oldName == newName) return;
            newName = PathUtility.MakeUsable(newName, Loc.main.Unnamed_Blueprint);
            newName = PathUtility.AutoNameExisting(newName, GetBlueprintsList());
            GetBlueprintsList().Rename(oldName, newName);
            IFolder oldPath = GetPath(oldName);
            IFolder newPath = GetPath(newName);
            if (oldPath.Exists())
                oldPath.Move(newPath);
        }

        void I_SavingBase.Delete(string name)
        {
            GetPath(name).Delete();
            GetBlueprintsList().Remove(name);
        }

        OrderedPathList I_SavingBase.GetOrderer()
        {
            return GetBlueprintsList();
        }

        private static IFolder GetPath(string name)
        {
            return FileLocations.BlueprintsFolder.GetFolder(name);
        }

        private static OrderedPathList GetBlueprintsList()
        {
            if (!FileLocations.BlueprintsFolder.Exists())
                FileLocations.BlueprintsFolder.Create();
            var list = new List<IStorageObject>(FileLocations.BlueprintsFolder.GetFolders());
            return new OrderedPathList(FileLocations.BlueprintsFolder, list.ToArray());
        }
    }
}
