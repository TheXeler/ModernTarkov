namespace ModernTarkov
{
    internal static class TradeRepairProtocol
    {
        internal const string Path = "/client/game/profile/items/moving";
        internal const string ReceiptHeader = "X-ModernTarkov-Move-Receipt";
        internal const string SkillsHeader = "X-ModernTarkov-Skills-Version";
        internal const string QuestProgressHeader = "X-ModernTarkov-Quest-Progress";
        internal const string QuestProgressField = "modernTarkovQuestProgress";
        internal const string ColdRequest = "1";
        internal const string VersionField = "modernTarkovSkillsVersion";
        internal const string BaseField = "modernTarkovSkillsBase";
        internal const string CommonIndices = "modernTarkovSkillsCommonIndices";
        internal const string MasteringIndices = "modernTarkovSkillsMasteringIndices";
        internal const string Common = "Common";
        internal const string Mastering = "Mastering";

        internal static bool IsAction(string action) =>
            action == "TradingConfirm" || action == "RagFairBuyOffer" || action == "SellAllFromSavage" ||
            action == "TraderRepair" || action == "Repair" || action == "QuestComplete";
    }
}
