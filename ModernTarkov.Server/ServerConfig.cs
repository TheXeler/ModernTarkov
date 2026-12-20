namespace ModernTarkov.Server;

internal sealed class ServerConfig
{
    internal const string FileName = "ModernTarkov.Server.cfg";
    internal bool EmergencyExtract { get; private set; } = true;
    internal bool FikaDeployment { get; private set; } = true;
    internal bool FastReconnect { get; private set; } = true;
#if SPT41
    private const bool DefaultExtendedMarket = false;
#else
    private const bool DefaultExtendedMarket = true;
#endif
    internal bool ExtendedMarket { get; private set; } = DefaultExtendedMarket;
    internal bool PackedCategories { get; private set; } = true;
    internal bool MarketTiming { get; private set; }

    private static readonly string Template = $"""
        # ModernTarkov 服务端配置。保存后重启服务端生效。
        [Raid]
        # 允许已协商的 Fika 主机及其队员使用脱困和紧急撤离
        EmergencyExtract = true
        FikaDeployment = true
        FastReconnect = true

        [Market]

        # 扩展市场索引、跨请求货单索引、局部排序和支付查询。4.1.6 使用原生查价索引和过期筛选
        ExtendedMarket = {DefaultExtendedMarket.ToString().ToLowerInvariant()}

        # 允许客户端协商紧凑分类编码。关闭后仍支持普通分类增量。
        PackedCategories = true

        # 输出市场耗时和托管内存分配统计，首次调用及每 50 次调用记录一次。
        MarketTiming = false
        """;

    internal static ServerConfig Load(Action<string> warn)
    {
        var directory = Path.GetDirectoryName(typeof(ServerConfig).Assembly.Location);
        if (string.IsNullOrEmpty(directory))
            directory = Path.Combine(AppContext.BaseDirectory, "user", "mods", "ModernTarkov");
        return Read(Path.Combine(directory, FileName), warn);
    }

    internal static ServerConfig Read(string path, Action<string> warn)
    {
        var config = new ServerConfig();
        try
        {
            if (!File.Exists(path))
            {
                using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
                using var writer = new StreamWriter(stream, new System.Text.UTF8Encoding(true));
                writer.WriteLine(Template);
                return config;
            }

            var market = false;
            var raid = false;
            int number = 0;
            foreach (var raw in File.ReadLines(path))
            {
                number++;
                var comment = raw.IndexOfAny(['#', ';']);
                var line = (comment < 0 ? raw : raw[..comment]).Trim();
                if (line.Length == 0) continue;
                if (line.StartsWith('['))
                {
                    market = line.Equals("[Market]", StringComparison.OrdinalIgnoreCase);
                    raid = line.Equals("[Raid]", StringComparison.OrdinalIgnoreCase);
                    if (!market && !raid) warn($"{path}:{number} Unknown section, ignoring it.");
                    continue;
                }
                if (!market && !raid) continue;
                var separator = line.IndexOf('=');
                if (separator <= 0 || !bool.TryParse(line[(separator + 1)..].Trim(), out var value))
                {
                    warn($"{path}:{number} Expected key = true or false. Ignoring this line.");
                    continue;
                }
                if (raid)
                {
                    if (line[..separator].Trim().Equals("EmergencyExtract", StringComparison.OrdinalIgnoreCase))
                        config.EmergencyExtract = value;
                    else if (line[..separator].Trim().Equals("FikaDeployment", StringComparison.OrdinalIgnoreCase))
                        config.FikaDeployment = value;
                    else if (line[..separator].Trim().Equals("FastReconnect", StringComparison.OrdinalIgnoreCase))
                        config.FastReconnect = value;
                    else warn($"{path}:{number} Unknown raid setting, ignoring it.");
                    continue;
                }
                switch (line[..separator].Trim().ToLowerInvariant())
                {
                    case "extendedmarket": config.ExtendedMarket = value; break;
                    case "packedcategories": config.PackedCategories = value; break;
                    case "markettiming": config.MarketTiming = value; break;
                    default: warn($"{path}:{number} Unknown market setting, ignoring it."); break;
                }
            }
            return config;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            warn($"Cannot read or create {path}. Using defaults. {error.Message}");
            return new ServerConfig();
        }
    }
}
