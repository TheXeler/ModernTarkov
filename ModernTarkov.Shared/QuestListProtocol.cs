using System;

namespace ModernTarkov
{
    internal static class QuestListProtocol
    {
        internal const string TemplatesPath = "/client/quest/list";
        internal const string RepeatablesPath = "/client/repeatalbeQuests/activityPeriods";
        internal const string VersionHeader = "X-ModernTarkov-Quest-Version";
        internal const string ColdRequest = "1";
        internal const string VersionField = "modernTarkovQuestVersion";
        internal const string UnchangedField = "unchanged";
        internal const string ListField = "quests";

        internal static bool IsRoute(string path) =>
            string.Equals(path, TemplatesPath, StringComparison.Ordinal) ||
            string.Equals(path, RepeatablesPath, StringComparison.Ordinal);
    }
}
