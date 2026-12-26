using BepInEx.Unity.IL2CPP.Utils.Collections;
using Comfort.Common;
using Diz.LanguageExtensions;
using EFT;
using EFT.InventoryLogic;
using EFT.Quests;
using EFT.Trading;
using EFT.UI;
using Il2CppInterop.Runtime.Attributes;
using Il2CppInterop.Runtime.InteropTypes;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using SPTushonka.Reflection.Il2Cpp;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using TaskAutomation.Helpers;
using TMPro;
using UnityEngine;
using static EFT.Profile;
using Task = Il2CppSystem.Threading.Tasks.Task;
using TransactionTask = Il2CppSystem.Threading.Tasks.Task<Comfort.Common.IResult>;

#nullable enable

namespace TaskAutomation.MonoBehaviours
{
    public class UpdateMonoBehaviour : MonoBehaviour
    {
        private const string GPCOINTEMPLATEID = "5d235b4d86f7742e017bc88a";
        private readonly List<string> declinedHandoverItemConditions = new List<string>();
        private QuestController? questController;
        private bool cancellationRequested = false;
        private bool didInvestigate = false;
        private bool windowHandoverPending = false;
        private string? lastConditionHandoverItemId = null;
        private DateTime? lastRun = null;
        private Coroutine? runningCoroutine;
        private ITradingSession? tradingSession;
        private DialogWindowContext? windowContext;

        public UpdateMonoBehaviour(IntPtr pointer)
            : base(pointer)
        {
        }

        [HideFromIl2Cpp]
        internal void SetQuestController(QuestController questController)
        {
            this.questController = questController;
            if (Globals.Debug)
                LogHelper.LogInfo($"SetQuestController");
            this.startCoroutine();
        }

        [HideFromIl2Cpp]
        internal void SetSession(ITradingSession tradingSession)
        {
            this.tradingSession = tradingSession;
        }

        [HideFromIl2Cpp]
        internal void UnsetQuestController()
        {
            if (Globals.Debug)
                LogHelper.LogInfo($"UnsetQuestController");
            this.questController = null;
            this.stopCoroutine();
        }

        public void Update()
        {
            bool shouldInvestigate = Globals.Debug && Globals.InvestigateKeys.IsPressed();
            if (this.didInvestigate != shouldInvestigate)
            {
                this.didInvestigate = shouldInvestigate;
                if (shouldInvestigate)
                    this.investigate();
            }
            if (this.questController == null)
                return;
            if (HasRaidLoaded())
            {
                this.cancellationRequested = true;
                this.UnsetQuestController();
                return;
            }
            if (Globals.ResetDeclinedHandoverItemConditionsKeys.IsPressed() == false)
                return;
            if (this.lastRun == null)
                return;
            if (Globals.Debug)
                this.investigate();

            this.lastRun = null;
            this.stopCoroutine();

            this.windowContext = null;
            this.windowHandoverPending = false;
            this.lastConditionHandoverItemId = null;
            this.declinedHandoverItemConditions.Clear();
            LogHelper.LogInfoWithNotification($"Declined HandoverItem reset.");
            this.startCoroutine();
        }

        [HideFromIl2Cpp]
        internal static bool HasRaidLoaded()
        {
            if (Singleton<GameWorld>.Instantiated == false)
                return false;
            GameWorld gameWorld = Singleton<GameWorld>.Instance;
            return gameWorld != null && gameWorld.TryCast<HideoutGameWorld>() == null;
        }

        /// <summary>
        /// SPT 5.0 has internal helper quests without a name. They only track game state (story and dialogue
        /// triggers), the game never shows them and drives them itself, so they are never touched.
        /// </summary>
        [HideFromIl2Cpp]
        private static bool isHelperQuest(Quest quest)
        {
            string name = quest.Template.Name;
            return string.IsNullOrEmpty(name)
                || name == quest.Id
                || name.EndsWith(" name", StringComparison.OrdinalIgnoreCase);
        }

        [HideFromIl2Cpp]
        private static List<Condition> getTemplateConditions(Quest quest, EQuestStatus status)
        {
            var conditions = quest.Template?.Conditions;
            if (conditions == null || conditions.ContainsKey(status) == false)
                return new List<Condition>();
            return conditions[status].Cast<Il2CppSystem.Collections.Generic.IEnumerable<Condition>>().ToManagedList();
        }

        /// <summary>
        /// Story quests are the main story quests of the game and story chapters (for example from VisitAPI).
        /// Chapters are container quests: every finish condition is "complete quest X". Normal trader quests
        /// always have at least one real objective. The chapter and all quests it requires are part of the
        /// story line.
        /// </summary>
        [HideFromIl2Cpp]
        private static HashSet<string> getStoryQuestIds(List<Quest> quests)
        {
            HashSet<string> storyQuestIds = [];
            foreach (Quest quest in quests)
            {
                if (isHelperQuest(quest))
                    continue;
                if (quest.Template.IsMainQuest)
                    storyQuestIds.Add(quest.Id);
                List<Condition> finishConditions = getTemplateConditions(quest, EQuestStatus.AvailableForFinish);
                if (finishConditions.Count == 0
                    || finishConditions.All(condition => condition.TryCast<ConditionQuest>() != null) == false)
                    continue;
                storyQuestIds.Add(quest.Id);
                foreach (Condition condition in finishConditions)
                {
                    string? target = condition.TryCast<ConditionQuest>()?.target;
                    if (string.IsNullOrEmpty(target) == false)
                        storyQuestIds.Add(target!);
                }
            }
            return storyQuestIds;
        }

        [HideFromIl2Cpp]
        private static bool isQuestThatFailsByQuest(Quest quest, string target)
        {
            foreach (Condition condition in getTemplateConditions(quest, EQuestStatus.Fail))
            {
                if (condition.TryCast<ConditionQuest>()?.target == target)
                    return true;
            }
            return false;
        }

        [HideFromIl2Cpp]
        private List<Quest> getQuests()
        {
            if (this.questController == null)
                return new List<Quest>();
            return this.questController.Quests.Cast<Il2CppSystem.Collections.Generic.IEnumerable<Quest>>().ToManagedList();
        }

        [HideFromIl2Cpp]
        private void completeCondition(QuestController questController, Quest quest, Condition condition)
        {
            if (quest.IsConditionDone(condition))
                return;
            double value = condition.value;
            if (quest.ProgressCheckers.TryGetValue(condition, out ConditionProgressChecker progressChecker) == false)
                return;
            var connectorsManager = questController.ConditionsConnectorsManager;
            if (connectorsManager == null)
                return;
            progressChecker.SetCurrentValueGetter(
                (Il2CppSystem.Func<ConditionProgressChecker, double>)(Func<ConditionProgressChecker, double>)(_ => value));
            // Since EFT 1.x (SPT 5.0) the checker caches its current value and IsConditionDone reads that cache.
            // Replacing the getter does not clear it, so conditions that are not driven by a task counter
            // (leave item at location, place beacon, ...) stayed "not done". Test() re-reads the getter.
            progressChecker.Test();
            connectorsManager.SetConditionCurrentValue(questController.Profile, quest, condition, value, true);
            if (Globals.Debug)
                LogHelper.LogInfoWithNotification($"Skipped: {condition.FormattedDescription} for {quest.Template.Name}.");
        }

        /// <summary>
        /// Waits for a backend transaction and reports the result.
        /// </summary>
        [HideFromIl2Cpp]
        private IEnumerator waitFor(TransactionTask transaction, string successMessage)
        {
            while (transaction.IsCompleted == false)
                yield return null;
            try
            {
                if (transaction.IsFaulted || transaction.IsCanceled)
                    LogHelper.LogErrorToConsole($"Failed ({successMessage}): {transaction.Exception?.ToString()}");
                else if (transaction.Result.Failed)
                    LogHelper.LogErrorToConsole($"Failed ({successMessage}): {transaction.Result.Error}");
                else
                    LogHelper.LogInfoWithNotification(successMessage);
            }
            catch (Exception exception)
            {
                LogHelper.LogExceptionToConsole(exception);
            }
        }

        [HideFromIl2Cpp]
        private IEnumerator coroutine()
        {
            this.cancellationRequested = false;
            while (true)
            {
                if (Globals.Debug)
                    LogHelper.LogInfo($"Started new run.");
                yield return new WaitForSeconds(Globals.WaitForSeconds);
                this.lastRun = DateTime.Now;
                if (this.cancellationRequested)
                    yield break;
                if (this.questController == null)
                    yield break;
                List<Quest> startedQuests = new List<Quest>();
                List<Quest> allQuests = new List<Quest>();
                try
                {
                    List<Quest> quests = this.getQuests();
                    allQuests = quests.Where(this.isNotFinished).ToList();
                    startedQuests = allQuests.Where(quest => this.isStarted(quest) && isHelperQuest(quest) == false).ToList();
                    if (Globals.Debug)
                    {
                        LogHelper.LogInfo($"Handle started quests {startedQuests.Count}/{quests.Count}.");
                        foreach (EQuestStatus questStatus in Enum.GetValues(typeof(EQuestStatus)))
                            LogHelper.LogInfo($" - {questStatus} {allQuests.Count(quest => quest.QuestStatus == questStatus)}");
                    }
                }
                catch (Exception exception)
                {
                    LogHelper.LogExceptionToConsole(exception);
                }
                foreach (Quest startedQuest in startedQuests)
                {
                    if (this.cancellationRequested)
                        yield break;
                    TransactionTask? handover = null;
                    string name = string.Empty;
                    try
                    {
                        name = startedQuest.Template.Name;
                        if (this.shouldHandleQuest(startedQuest, allQuests))
                            handover = this.handleQuest(this.questController, startedQuest);
                        else if (Globals.Debug)
                            LogHelper.LogInfo($"blocked quest {name}.");
                    }
                    catch (Exception exception)
                    {
                        LogHelper.LogExceptionToConsole(exception);
                    }
                    if (handover != null)
                        yield return this.StartCoroutine(this.waitFor(handover, $"HandoverItem(s): {name}").WrapToIl2Cpp());
                    yield return new WaitForSeconds(Globals.WaitForSeconds);
                }
                yield return new WaitForSeconds(Globals.WaitForSeconds);
                //FinishQuests
                if (Globals.AutoCompleteQuests)
                {
                    if (Globals.Debug)
                        LogHelper.LogInfo($"Complete quests");
                    foreach (string id in this.getIdsReadyToComplete())
                    {
                        if (this.cancellationRequested)
                            yield break;
                        TransactionTask? finish = null;
                        string name = string.Empty;
                        try
                        {
                            Quest? questToComplete = this.getQuestById(id);
                            if (questToComplete == null)
                                continue;
                            name = questToComplete.Template.Name;
                            if (Globals.Debug)
                                LogHelper.LogInfo($"AvailableForFinish {name}");
                            finish = this.questController.TryFinishQuestAsync(questToComplete);
                        }
                        catch (Exception exception)
                        {
                            LogHelper.LogExceptionToConsole(exception);
                        }
                        if (finish != null)
                            yield return this.StartCoroutine(this.waitFor(finish, $"Completed: {name}").WrapToIl2Cpp());
                        yield return new WaitForSeconds(Globals.WaitForSeconds);
                    }
                }
                //StartQuests
                if (Globals.AutoAcceptQuests)
                {
                    if (Globals.Debug)
                        LogHelper.LogInfo($"Start quests");
                    foreach (string id in this.getIdsReadyToStart())
                    {
                        if (this.cancellationRequested)
                            yield break;
                        Il2CppSystem.Threading.Tasks.Task<OperationResult<QuestAcceptResult>>? accept = null;
                        string name = string.Empty;
                        try
                        {
                            Quest? questToStart = this.getQuestById(id);
                            if (questToStart == null)
                                continue;
                            if (Globals.AutoAcceptScavQuests == false
                                && this.questController.IsQuestForCurrentProfile(questToStart) == false)
                                continue;
                            name = questToStart.Template.Name;
                            if (Globals.Debug)
                                LogHelper.LogInfo($"AvailableForStart {describe(questToStart)}");
                            // Same two steps as the game's own "accept" button: plan, then run the transaction.
                            accept = this.questController.AcceptQuest(questToStart, simulate: true);
                        }
                        catch (Exception exception)
                        {
                            LogHelper.LogExceptionToConsole(exception);
                        }
                        if (accept == null)
                            continue;
                        while (accept.IsCompleted == false)
                            yield return null;
                        TransactionTask? commit = null;
                        try
                        {
                            if (accept.IsFaulted || accept.IsCanceled)
                                LogHelper.LogErrorToConsole($"Failed to accept {name}: {accept.Exception?.ToString()}");
                            else if (accept.Result.Failed)
                                LogHelper.LogErrorToConsole($"Failed to accept {name}: {accept.Result.Error?.ToString()}");
                            else
                                commit = this.questController.InventoryController.TryRunNetworkTransaction(accept.Result);
                        }
                        catch (Exception exception)
                        {
                            LogHelper.LogExceptionToConsole(exception);
                        }
                        if (commit != null)
                            yield return this.StartCoroutine(this.waitFor(commit, $"Accepted: {name}").WrapToIl2Cpp());
                        yield return new WaitForSeconds(Globals.WaitForSeconds);
                    }
                }
                if (this.cancellationRequested)
                    yield break;
                //FailedQuests
                if (Globals.Debug)
                    LogHelper.LogInfo($"Check for failed quest.");
                Task? fail = null;
                try
                {
                    Quest? failedQuest = this.getQuests().FirstOrDefault(quest => this.isMarkedAsFailed(quest)
                        && isHelperQuest(quest) == false
                        && this.questController.IsQuestForCurrentProfile(quest));
                    if (failedQuest != null)
                    {
                        if (Globals.Debug)
                            LogHelper.LogInfo($"FailConditional {failedQuest.Template.Name}");
                        fail = this.questController.FailConditionalAsync(failedQuest);
                    }
                }
                catch (Exception exception)
                {
                    LogHelper.LogExceptionToConsole(exception);
                }
                if (fail != null)
                {
                    while (fail.IsCompleted == false)
                        yield return null;
                    if (fail.IsFaulted)
                        LogHelper.LogErrorToConsole($"Failed to fail a quest: {fail.Exception?.ToString()}");
                    yield return new WaitForSeconds(Globals.WaitForSeconds);
                }
            }
        }

        [HideFromIl2Cpp]
        private static string describe(Quest quest)
        {
            QuestTemplate template = quest.Template;
            string conditions = string.Join(",", getTemplateConditions(quest, EQuestStatus.AvailableForFinish)
                .Select(condition => condition.GetIl2CppType().Name));
            return $"{template.Name} (id={quest.Id}, trader={template.TraderId}, type={template.QuestType}, "
                + $"dialog={template.DialogId.HasValue}, mainQuest={template.IsMainQuest}, finish=[{conditions}])";
        }

        [HideFromIl2Cpp]
        private List<string> getIdsReadyToComplete()
        {
            try
            {
                List<Quest> quests = this.getQuests();
                return quests.Where(quest => isHelperQuest(quest) == false && this.isReadyToFinish(quest, quests))
                    .Select(quest => quest.Id)
                    .ToList();
            }
            catch (Exception exception)
            {
                LogHelper.LogExceptionToConsole(exception);
                return new List<string>();
            }
        }

        [HideFromIl2Cpp]
        private List<string> getIdsReadyToStart()
        {
            try
            {
                List<Quest> quests = this.getQuests();
                HashSet<string> storyQuestIds = Globals.SkipDialogueQuests ? getStoryQuestIds(quests) : [];
                return quests.Where(quest => isHelperQuest(quest) == false
                        && this.isReadyToStart(quest)
                        && storyQuestIds.Contains(quest.Id) == false)
                    .Select(quest => quest.Id)
                    .ToList();
            }
            catch (Exception exception)
            {
                LogHelper.LogExceptionToConsole(exception);
                return new List<string>();
            }
        }

        [HideFromIl2Cpp]
        private int getItemCount(string templateId)
        {
            if (this.questController == null)
                return 0;
            int count = 0;
            Inventory inventory = this.questController.Profile.Inventory;
            IEnumerable<Item> items = inventory.GetAllItemByTemplate(templateId).ToManagedList()
                .Where(item => this.isUsableForHandover(inventory, item));
            foreach (Item item in items)
                count += item.StackObjectsCount;
            return count;
        }

        [HideFromIl2Cpp]
        private Item[] getItemsAllowedToHandover(double take, Item[] result)
        {
            return result.Where(item => this.isAllowToHandover(item, take)).Take((int)take).ToArray();
        }

        [HideFromIl2Cpp]
        private Quest? getQuestById(string id)
        {
            return this.getQuests().FirstOrDefault(quest => quest.Id == id);
        }

        /// <summary>
        /// Handle quest for automation
        /// </summary>
        /// <returns>The running handover transaction, or null if nothing was handed over.</returns>
        [HideFromIl2Cpp]
        private TransactionTask? handleQuest(QuestController questController, Quest quest)
        {
            if (quest.QuestStatus != EQuestStatus.Started)
                return null;
            if (this.windowHandoverPending || this.isHandoverQuestItemsWindowOpen())
                return null;
            if (this.lastConditionHandoverItemIsDeclined())
                this.declinedHandoverItemConditions.Add(this.lastConditionHandoverItemId!);
            foreach (Condition condition in quest.NecessaryConditions.ToManagedList())
            {
                if (this.cancellationRequested)
                    return null;
                if (Globals.Debug)
                    LogHelper.LogInfo($" - {condition.GetIl2CppType().Name} {condition.FormattedDescription} IsNecessary:{condition.IsNecessary} Done:{quest.IsConditionDone(condition)}");
                if (quest.IsConditionDone(condition))
                    continue;

                if (condition.TryCast<ConditionHandoverItem>() is { } conditionHandoverItem)
                {
                    bool isRecentlyDeclined = this.declinedHandoverItemConditions.Contains(conditionHandoverItem.id.ToString());
                    if (isRecentlyDeclined)
                    {
                        if (Globals.Debug)
                            LogHelper.LogInfo($"ConditionHandoverItem: {conditionHandoverItem.id} recently declined.");
                        continue;
                    }
                    if (Globals.SkipFindAndObtain && conditionHandoverItem.onlyFoundInRaid == false)
                    {
                        this.completeCondition(questController, quest, condition);
                    }
                    else if (Globals.SkipFindInRaid && conditionHandoverItem.onlyFoundInRaid)
                    {
                        this.completeCondition(questController, quest, condition);
                    }
                    else if ((Globals.AutoHandoverFindInRaid && conditionHandoverItem.onlyFoundInRaid == true)
                          || (Globals.AutoHandoverObtain && conditionHandoverItem.onlyFoundInRaid == false))
                    {
                        if (quest.ProgressCheckers.TryGetValue(condition, out ConditionProgressChecker conditionProgressChecker) == false)
                            continue;
                        double handoverValue = 0;
                        double currentValue = conditionProgressChecker.CurrentValue;
                        double expectedValue = condition.value;
                        if (currentValue < expectedValue)
                            handoverValue = expectedValue - currentValue;
                        Inventory inventory = questController.Profile.Inventory;
                        // The same candidates the game offers in its own handover button.
                        Item[]? result = questController.GetItemsForCondition(conditionHandoverItem)
                            ?.Where(item => this.isUsableForHandover(inventory, item)).ToArray();
                        if (result == null || result.Length == 0)
                            continue;
                        if (this.isBlockedCurrency(result.FirstOrDefault(), (int)handoverValue))
                            continue;
                        handoverValue = result.Length;
                        if (Globals.Debug)
                            LogHelper.LogInfo($"{quest.Template.Name} HandoverItem(s): currentValue={currentValue}, expectedValue={expectedValue}, handoverValue={result.Length} done={quest.IsConditionDone(condition)} test={conditionProgressChecker.Test()}");
                        if (handoverValue == 0)
                            continue;
                        if (this.shouldShowHandoverQuestItemsWindow(quest, conditionHandoverItem, result) == false)
                        {
                            result = this.getItemsAllowedToHandover(take: handoverValue, result);
                            return this.handoverItems(questController, result, quest, conditionHandoverItem);
                        }
                        result = this.getItemsAllowedToHandover(take: 100, result);
                        this.showHandoverQuestItemsWindow(questController, quest, conditionHandoverItem, result, currentValue);
                        return null;
                    }
                }
                else if (condition.TryCast<ConditionWeaponAssembly>() is { } conditionWeaponAssembly)
                {
                    if (Globals.SkipWeaponAssembly)
                        this.completeCondition(questController, quest, condition);
                    else if (Globals.BlockTurnInWeapons == false)
                    {
                        Inventory inventory = questController.Profile.Inventory;
                        var playerItems = inventory.GetPlayerItems(EPlayerItems.NonQuestItemsExceptHideoutStashes);
                        Item[] weapons = Inventory.GetWeaponAssembly(playerItems, conditionWeaponAssembly).ToManagedList()
                            .Where(item => this.isUsableForHandover(inventory, item)).ToArray();
                        if (weapons.Length == 0)
                            continue;
                        return this.handoverItems(questController, weapons, quest, conditionWeaponAssembly);
                    }
                }
                else if (condition.TryCast<ConditionFindItem>() is { } conditionFindItem)
                {
                    if (Globals.SkipFindAndObtain && conditionFindItem.onlyFoundInRaid == false)
                        this.completeCondition(questController, quest, condition);
                    if (Globals.SkipFindInRaid && conditionFindItem.onlyFoundInRaid)
                        this.completeCondition(questController, quest, condition);
                }
                else if (condition.TryCast<ConditionCounterCreator>() is { } conditionCounterCreator)
                {
                    if (Globals.SkipElimination && conditionCounterCreator.type == QuestTemplate.EQuestType.Elimination)
                        this.completeCondition(questController, quest, condition);
                    else if (Globals.SkipVisitPlace && conditionCounterCreator.type == QuestTemplate.EQuestType.Exploration)
                        this.completeCondition(questController, quest, condition);
                    else if (Globals.SkipVisitPlace && conditionCounterCreator.type == QuestTemplate.EQuestType.Discover)
                        this.completeCondition(questController, quest, condition);
                    else if (Globals.SkipSkill && conditionCounterCreator.type == QuestTemplate.EQuestType.Experience)
                        this.completeCondition(questController, quest, condition);
                    else if (Globals.SkipSurviveAndExtract && conditionCounterCreator.type == QuestTemplate.EQuestType.Completion)
                        this.completeCondition(questController, quest, condition);
                    else if (Globals.Debug)
                        LogHelper.LogInfo($"ConditionCounterCreator: {conditionCounterCreator.type} not handled.");
                }
                else if (condition.TryCast<ConditionVisitPlace>() != null)
                {
                    if (Globals.SkipVisitPlace)
                        this.completeCondition(questController, quest, condition);
                }
                else if (condition.TryCast<ConditionLeaveItemAtLocation>() != null)
                {
                    if (Globals.SkipLeaveItemAtLocation)
                        this.completeCondition(questController, quest, condition);
                }
                else if (condition.TryCast<ConditionTraderLoyalty>() != null)
                {
                    if (Globals.SkipTraderLoyalty)
                        this.completeCondition(questController, quest, condition);
                }
                else if (condition.TryCast<ConditionPlaceBeacon>() != null)
                {
                    if (Globals.SkipPlaceBeacon)
                        this.completeCondition(questController, quest, condition);
                }
                else if (condition.TryCast<ConditionSkill>() != null)
                {
                    if (Globals.SkipSkill)
                        this.completeCondition(questController, quest, condition);
                }
                else if (condition.TryCast<ConditionSellItemToTrader>() != null)
                {
                    if (Globals.SkipSellItemToTrader)
                        this.completeCondition(questController, quest, condition);
                }
                else if (Globals.Debug)
                    LogHelper.LogInfo($"ConditionType: {condition.GetIl2CppType().Name} not handled.");
            }
            return null;
        }

        [HideFromIl2Cpp]
        private TransactionTask? handoverItems(QuestController questController, Item[] items, Quest quest, ConditionItem condition)
        {
            if (items.Length == 0)
                return null;
            // Same steps as the game's own handover button: plan, then run the transaction.
            var handoverItems = condition.ConvertToHandoverItems(quest, new Il2CppReferenceArray<Item>(items));
            var plan = questController.HandoverItem(quest, condition, handoverItems, simulate: true);
            if (plan.Failed)
            {
                LogHelper.LogErrorToConsole($"Failed to hand over items for {quest.Template.Name}: {plan.Error?.ToString()}");
                return null;
            }
            return questController.InventoryController.TryRunNetworkTransaction(plan);
        }

        [HideFromIl2Cpp]
        private void investigate()
        {
            TimeSpan? dtm = DateTime.Now - this.lastRun;
            LogHelper.LogInfoWithNotification($"TA: Last run: {dtm?.Seconds ?? -1} seconds ago.");
            if (HasRaidLoaded())
                LogHelper.LogErrorWithNotification($"TA: Appears to have a raid loaded.");
            if (this.questController == null)
                LogHelper.LogErrorWithNotification("TA: No questController");
            if (this.cancellationRequested)
                LogHelper.LogErrorWithNotification("TA: CancellationRequested");

            LogHelper.LogInfoWithNotification($"TA: QuestController: {this.getQuests().Count} quests.");
        }

        [HideFromIl2Cpp]
        private bool isAllowToHandover(Item item, double handoverValue)
        {
            return this.isInEquipmentSlot(item) == false
                && this.isBlockedWeapon(item) == false
                && this.isPartOfWeaponOrArmor(item) == false
                && this.isBlockedCurrency(item, (int)handoverValue) == false
                && this.isFilledCompoundItem(item) == false
                && this.isFilledWithPlates(item) == false;
        }

        [HideFromIl2Cpp]
        private bool isBlockedCurrency(Item item, int handoverValue)
        {
            if (item.TryCast<Money>() == null)
                return false;
            else if (Globals.BlockTurnInCurrency)
                return true;
            int itemCount = this.getItemCount(item.StringTemplateId);
            if (item.StringTemplateId == GPCOINTEMPLATEID)
                handoverValue = (int)(handoverValue * Globals.ThresholdGPCoinHandover);
            handoverValue = (int)(handoverValue * Globals.ThresholdCurrencyHandover);
            if (Globals.Debug)
                LogHelper.LogInfo($"count: {itemCount}, expected: {handoverValue}");
            return itemCount < handoverValue;
        }

        [HideFromIl2Cpp]
        private bool isBlockedWeapon(Item item)
        {
            if (Globals.BlockTurnInWeapons == false)
                return false;
            else if (item.TryCast<Weapon>() != null)
                return true;
            return false;
        }

        [HideFromIl2Cpp]
        private bool isEquipmentSlot(ItemAddress itemAddress)
        {
            if (itemAddress?.Container == null)
                return false;
            if (Globals.Debug)
                LogHelper.LogInfo($"ItemAddress {itemAddress.Container.ID} {itemAddress.GetIl2CppType().Name}");
            string? containerId = itemAddress.Container.ID?.ToLower();
            if (containerId == null)
                return false;
            else if (containerId == "firstprimaryweapon"
                 || containerId == "secondprimaryweapon"
                 || containerId == "headwear"
                 || containerId == "earpiece"
                 || containerId == "facecover"
                 || containerId == "eyewear"
                 || containerId == "tacticalvest"
                 || containerId == "armorvest"
                 || containerId == "backpack"
                 || containerId == "pocket1"
                 || containerId == "pocket2"
                 || containerId == "pocket3"
                 || containerId == "pocket4"
                 || containerId == "pocket5"
                 || containerId == "pocket6"
                 || containerId == "armband"
                 || containerId == "holster"
                 || containerId == "scabbard"
                 || containerId == "securedcontainer")
                return true;
            return false;
        }

        [HideFromIl2Cpp]
        private bool isFilledCompoundItem(CompoundItem compoundItem)
        {
            return compoundItem.Containers.ToManagedList()
                .Any(container => container.Items.ToManagedList().Count > 0);
        }

        [HideFromIl2Cpp]
        private bool isFilledCompoundItem(Item item)
        {
            if (Globals.Debug)
                LogHelper.LogInfo($"itemtype: {item.GetIl2CppType().Name}");
            return item.IsContainer
                && item.TryCast<CompoundItem>() is { } container
                && this.isFilledCompoundItem(container);
        }

        [HideFromIl2Cpp]
        private bool isFilledWithPlates(Item item)
        {
            foreach (IItemComponent component in item.Components.ToManagedList())
            {
                if (((Il2CppObjectBase)component).TryCast<ArmorHolderComponent>() is { } armorHolderComponent
                    && this.isFilledWithPlates(armorHolderComponent))
                    return true;
            }
            return false;
        }

        [HideFromIl2Cpp]
        private bool isFilledWithPlates(ArmorHolderComponent armorHolderComponent)
        {
            return armorHolderComponent.MoveAbleArmorSlots.ToManagedList().Any(slot =>
                slot.ContainedItem?.TryCast<ArmorPlate>() is { } armorPlate
                && armorPlate.Armor.ArmorClass > Globals.BlockTurnInArmorPlateLevelHigherThan);
        }

        [HideFromIl2Cpp]
        private bool isHandoverQuestItemsWindowOpen()
        {
            HandoverQuestItemsWindow? handoverItemsWindow = ItemUiContext.Instance?.HandoverQuestItemsWindow;
            return handoverItemsWindow != null && handoverItemsWindow.Open;
        }

        [HideFromIl2Cpp]
        private bool isInEquipmentSlot(Item item)
        {
            if (this.isEquipmentSlot(item.CurrentAddress))
                return true;
            return false;
        }

        /// <summary>
        /// The game collects handover candidates from the whole inventory (stash, equipment, quest items and sorting table).
        /// With OnlyFromStash only items whose root container is the stash, sorting table or a quest item stash are used, so worn gear and
        /// everything inside it (backpack, vest, pockets, secured container, weapons) is never handed over.
        /// </summary>
        [HideFromIl2Cpp]
        private bool isUsableForHandover(Inventory inventory, Item item)
        {
            if (Globals.OnlyFromStash == false)
                return true;
            // Full parent chain (not GetRootItem, which stops at the first non-merging container like a case).
            Item root = item.GetAllParentItemsAndSelf().ToManagedList().Last();
            bool isStorage = isSameItem(root, inventory.Stash)
                || isSameItem(root, inventory.SortingTable)
                || isSameItem(root, inventory.QuestStashItems)
                || isSameItem(root, inventory.QuestRaidItems);
            if (Globals.Debug && isStorage == false)
                LogHelper.LogInfo($"OnlyFromStash: skip {item.LocalizedName()} ({item.Id}), root {root?.GetIl2CppType().Name}");
            return isStorage;
        }

        [HideFromIl2Cpp]
        private static bool isSameItem(Item item, Item? other)
        {
            return other != null && item.Pointer == other.Pointer;
        }

        [HideFromIl2Cpp]
        private bool isMarkedAsFailed(Quest quest)
        {
            return quest.QuestStatus == EQuestStatus.MarkedAsFailed;
        }

        [HideFromIl2Cpp]
        private bool isMarkedAsFailRestartable(Quest quest)
        {
            return Globals.AutoRestartFailedQuests
                && quest.QuestStatus == EQuestStatus.FailRestartable;
        }

        [HideFromIl2Cpp]
        private bool isNotFinished(Quest quest)
        {
            return quest.QuestStatus != EQuestStatus.Success;
        }

        [HideFromIl2Cpp]
        private bool isPartOfWeaponOrArmor(Item item)
        {
            if (Globals.Debug)
                LogHelper.LogInfo($"WeaponOrArmor: check {item.LocalizedName()} ");
            IContainer? container = item.CurrentAddress?.Container;
            if (container != null
                && ((Il2CppObjectBase)container).TryCast<Slot>() is { } slot
                && (slot.ParentItem.TryCast<Weapon>() != null || slot.ParentItem.TryCast<ArmoredEquipment>() != null))
            {
                if (Globals.Debug)
                    LogHelper.LogInfo($"WeaponOrArmor: {item.Id} SlotParentItemType: {slot.ParentItem.GetIl2CppType().Name}");
                return true;
            }
            return false;
        }

        [HideFromIl2Cpp]
        private bool isQuestThatFailsOtherTasks(Quest quest, List<Quest> quests)
        {
            string questId = quest.Template.Id;
            return quests.Any(other => isQuestThatFailsByQuest(other, questId));
        }

        [HideFromIl2Cpp]
        private bool isReadyToFinish(Quest quest, List<Quest> allQuests)
        {
            string traderId = quest.Template.TraderId;
            return this.isUnlockedTrader(traderId)
                && quest.QuestStatus == EQuestStatus.AvailableForFinish
                // The game finishes "instant complete" quests on its own.
                && QuestController.IsAwaitingInstantFinish(quest) == false
                && (Globals.AutoHandleQuestsThatFailOther
                || this.isQuestThatFailsOtherTasks(quest, allQuests) == false);
        }

        [HideFromIl2Cpp]
        private bool isReadyToStart(Quest quest)
        {
            return (quest.QuestStatus == EQuestStatus.AvailableForStart
                || this.isMarkedAsFailRestartable(quest))
                && this.shouldAcceptQuestThatCanFail(quest)
                && this.shouldAcceptDailyQuists(quest)
                && this.shouldAcceptDialogueQuest(quest)
                && this.isUnlockedTrader(quest.Template.TraderId);
        }

        [HideFromIl2Cpp]
        private bool isStarted(Quest quest)
        {
            return quest.QuestStatus == EQuestStatus.Started;
        }

        [HideFromIl2Cpp]
        private bool isUnlockedTrader(string traderId)
        {
            if (this.questController == null)
                return false;
            if (this.questController.Profile.TryGetTraderInfo(traderId, out var traderInfo) == false)
                return false;
            bool shouldBlockLightKeeper = Globals.AcceptLightKeeperOutOfRaid == false && traderId == TraderInfo.LIGHT_KEEPER_TRADER_ID;
            if (shouldBlockLightKeeper)
                return false;
            bool shouldBlockBTR = Globals.AcceptBTROutOfRaid == false && traderId == TraderInfo.BTR_TRADER_ID;
            if (shouldBlockBTR)
                return false;
            return traderInfo.Unlocked;
        }

        [HideFromIl2Cpp]
        private bool lastConditionHandoverItemIsDeclined()
        {
            return this.windowContext != null
                && this.lastConditionHandoverItemId != null
                && this.windowContext._result == false;
        }

        [HideFromIl2Cpp]
        private bool shouldAcceptDailyQuists(Quest quest)
        {
            if (Globals.AutoAcceptDailyQuests)
                return true;
            return quest.Template.TryCast<RepeatableQuestTemplate>() == null;
        }

        [HideFromIl2Cpp]
        private bool shouldAcceptDialogueQuest(Quest quest)
        {
            if (Globals.SkipDialogueQuests == false)
                return true;
            return quest.Template.DialogId.HasValue == false;
        }

        [HideFromIl2Cpp]
        private bool shouldAcceptQuestThatCanFail(Quest quest)
        {
            bool canFail = getTemplateConditions(quest, EQuestStatus.Fail)
                .Any(condition => condition.TryCast<ConditionQuest>() == null);
            if (canFail == false)
                return true;
            else if (Globals.AutoAcceptQuestsThatCanFail)
                return true;
            return false;
        }

        [HideFromIl2Cpp]
        private bool shouldHandleQuest(Quest quest, List<Quest> allQuests)
        {
            return Globals.AutoHandleQuestsThatFailOther
                || this.isQuestThatFailsOtherTasks(quest, allQuests) == false;
        }

        [HideFromIl2Cpp]
        private bool shouldShowHandoverQuestItemsWindow(Quest quest, ConditionHandoverItem conditionHandoverItem, Item[] items)
        {
            if (Globals.UseHandoverQuestItemsWindow)
                return true;
            if (conditionHandoverItem.onlyFoundInRaid == false)
                return false;
            string? checkTemplateId = null;
            foreach (Item item in items)
            {
                string templateId = item.StringTemplateId;
                if (checkTemplateId == null)
                    checkTemplateId = templateId;
                else if (checkTemplateId != templateId)
                    return true;
            }
            return false;
        }

        [HideFromIl2Cpp]
        private void showHandoverQuestItemsWindow(QuestController questController, Quest quest, ConditionHandoverItem conditionHandoverItem, Item[] result, double currentValue)
        {
            string traderId = quest.Template.TraderId;
            Trader? trader = this.tradingSession?.GetTrader(traderId);
            if (trader == null)
                return;
            ItemController? traderController = trader.TraderController;
            if (traderController == null)
                return;
            HandoverQuestItemsWindow handoverItemsWindow = ItemUiContext.Instance.HandoverQuestItemsWindow;
            string name = quest.Template.Name;
            this.lastConditionHandoverItemId = conditionHandoverItem.id.ToString();
            Action<Il2CppReferenceArray<Item>> accept = items =>
            {
                try
                {
                    TransactionTask? handover = this.handoverItems(questController, items.ToArray(), quest, conditionHandoverItem);
                    if (handover == null)
                        return;
                    this.windowHandoverPending = true;
                    this.StartCoroutine(this.waitForWindowHandover(handover, $"HandoverItem(s): {name}").WrapToIl2Cpp());
                }
                catch (Exception exception)
                {
                    LogHelper.LogExceptionToConsole(exception);
                }
            };
            this.windowContext = handoverItemsWindow.Show(
                conditionHandoverItem,
                currentValue,
                new Il2CppReferenceArray<Item>(result),
                questController.Profile,
                traderController,
                (Il2CppSystem.Action<Il2CppReferenceArray<Item>>)accept,
                canShowCloseButton: true);
            string text = ((TMP_Text)handoverItemsWindow.Caption).text;
            text = text.Replace("to trader", $"to {trader.LocalizedName}");
            text += $" for quests: {name}";
            ((TMP_Text)handoverItemsWindow.Caption).text = text;
        }

        [HideFromIl2Cpp]
        private IEnumerator waitForWindowHandover(TransactionTask transaction, string successMessage)
        {
            yield return this.StartCoroutine(this.waitFor(transaction, successMessage).WrapToIl2Cpp());
            this.windowHandoverPending = false;
        }

        [HideFromIl2Cpp]
        private void startCoroutine()
        {
            if (this.runningCoroutine == null)
            {
                this.runningCoroutine = this.StartCoroutine(this.coroutine().WrapToIl2Cpp());
                if (Globals.Debug)
                    LogHelper.LogInfoWithNotification("Started coroutine");
            }
        }

        [HideFromIl2Cpp]
        private void stopCoroutine()
        {
            if (this.runningCoroutine != null)
                this.StopCoroutine(this.runningCoroutine);
            this.runningCoroutine = null;
            if (Globals.Debug)
                LogHelper.LogInfoWithNotification("Stopped coroutine");
        }
    }
}