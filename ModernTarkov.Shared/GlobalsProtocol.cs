using System;

namespace ModernTarkov
{
    internal static class GlobalsProtocol
    {
        internal const string Path = "/client/globals";
        internal const string ConfigField = "config";
        internal const string ResetField = "SkillFatigueReset";

        internal static bool TryRoundReset(double value, out int result)
        {
            var rounded = Math.Round(value, MidpointRounding.AwayFromZero);
            if (double.IsNaN(rounded) || rounded < int.MinValue || rounded > int.MaxValue)
            {
                result = default;
                return false;
            }

            result = (int)rounded;
            return true;
        }
    }
}
