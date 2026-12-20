#nullable enable
using System;

namespace ModernTarkov
{
    internal static partial class VersionProtocol
    {
        internal const string ExtractionPath = "/moderntarkov/emergency-extract/v1";
        internal const string DeploymentPath = "/moderntarkov/fika/deployment/v1";
        internal const string ContinuityPath = "/moderntarkov/fika/continuity/v1";
        internal const string StartPath = "/client/game/start";
        internal const string Header = "X-ModernTarkov-Version";
        internal const string AcceptedHeader = "X-ModernTarkov-Accepted-Version";
        internal const string ServerVersionHeader = "X-ModernTarkov-Server-Version";
        internal const string FeeField = "modernTarkovListingFee";
        internal const string FeePath = "/client/ragfair/offerfees";
        internal const string SearchPath = "/client/ragfair/find";
        internal const string CategoriesHeader = "X-ModernTarkov-Market-Categories";
        internal const string CategoriesVersion = "modernTarkovCategoriesVersion";
        internal const string CategoriesBase = "modernTarkovCategoriesBase";
        internal const string CategoriesRemoved = "modernTarkovCategoriesRemoved";
        internal const string CategoriesCount = "modernTarkovCategoriesCount";
        internal const string PackedHeader = "X-ModernTarkov-Packed-Categories";
        internal const string PackedField = "modernTarkovPackedCategories";

        private static readonly Version LocalVersion = Version.Parse(Current);

        internal static bool IsCompatible(string? reported) =>
            ParseVersion(reported) is { } version && version.Major == LocalVersion.Major &&
            version.Minor == LocalVersion.Minor;

        internal static Version? ParseVersion(string? reported) =>
            reported != null && reported.Length <= 32 && Version.TryParse(reported, out var version) &&
            version.Build >= 0 && version.Revision < 0 &&
            string.Equals(reported, version.ToString(3), StringComparison.Ordinal) ? version : null;
    }
}
