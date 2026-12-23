using EFT.Quests;
using EFT.UI;
using HarmonyLib;
using SPTushonka.Reflection.Patching;
using SPTushonka.Reflection.Utils;
using System.Reflection;
using TaskAutomation.Helpers;
using TaskAutomation.MonoBehaviours;

namespace TaskAutomation.Patches.Screens
{
    internal class InventoryScreen_Show : ModulePatch
    {
        protected override MethodBase GetTargetMethod()
        {
            return AccessTools.FirstMethod(typeof(InventoryScreen), this.IsTargetMethod);
        }

        [PatchPostfix]
        private static void PatchPostfix(QuestController questController)
        {
            if (UpdateMonoBehaviour.HasRaidLoaded() || questController == null)
                return;
            var session = ClientAppUtils.GetMainApp()?.Session;
            if (session == null)
            {
                LogHelper.LogError("No backend session, Task Automation stays inactive.");
                return;
            }
            if (Globals.Debug)
                LogHelper.LogInfo($"Found questController and session.");
            Plugin.Behaviour.SetSession(session);
            Plugin.Behaviour.SetQuestController(questController);
        }

        private bool IsTargetMethod(MethodInfo method)
        {
            ParameterInfo[] parameters = method.GetParameters();
            return method.Name == nameof(InventoryScreen.Show)
                && parameters.Length != 1;
        }
    }
}
