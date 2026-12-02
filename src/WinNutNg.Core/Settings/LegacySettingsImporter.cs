using System.Globalization;
using System.Xml;
using System.Xml.Linq;
using Microsoft.Extensions.Logging;
using WinNutNg.Core.Platform;

namespace WinNutNg.Core.Settings;

/// <summary>Imports settings from WinNUT-Client 2.x (the VB.NET app), including its DPAPI-protected credentials.</summary>
public static class LegacySettingsImporter
{
    private const string PlaceholderHost = "nutserver host";

    /// <summary>Finds the newest WinNUT-Client 2.x <c>user.config</c>, or null if there is none.</summary>
    public static string? FindLegacyConfig(string? localAppData = null)
    {
        var root = Path.Combine(localAppData ?? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NUTDotNet");
        if (!Directory.Exists(root))
        {
            return null;
        }

        return Directory.EnumerateDirectories(root, "WinNUT-Client*")
            .SelectMany(d => Directory.EnumerateFiles(d, "user.config", SearchOption.AllDirectories))
            .Select(f => new FileInfo(f))
            .OrderByDescending(f => f.LastWriteTimeUtc)
            .FirstOrDefault()?.FullName;
    }

    /// <summary>Converts a 2.x <c>user.config</c>. Returns null if it never had a server configured.</summary>
    public static AppSettings? Import(string userConfigPath)
    {
        XDocument doc;
        using (var reader = XmlReader.Create(userConfigPath, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit }))
        {
            doc = XDocument.Load(reader);
        }

        var section = doc.Root?.Element("userSettings")?.Elements()
            .FirstOrDefault(e => e.Name.LocalName.EndsWith("MySettings", StringComparison.Ordinal));
        if (section is null)
        {
            return null;
        }

        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var setting in section.Elements("setting"))
        {
            var name = (string?)setting.Attribute("name");
            var value = setting.Element("value");
            if (name is null || value is null)
            {
                continue;
            }

            // SerializedProtectedString is stored as XML with a ProtectedValue child.
            var protectedValue = value.Descendants().FirstOrDefault(e => e.Name.LocalName == "ProtectedValue");
            values[name] = protectedValue is not null ? SecretProtector.UnprotectLegacy(protectedValue.Value) : value.Value;
        }

        var host = Get("NUT_ServerAddress");
        if (string.IsNullOrWhiteSpace(host) || host == PlaceholderHost)
        {
            return null;
        }

        var settings = new AppSettings();
        var ups = new UpsProfile
        {
            Host = host,
            Port = Int("NUT_ServerPort", 3493),
            UpsName = Get("NUT_UPSName") ?? "ups",
            Username = NullIfEmpty(Get("NUT_Username")),
            PollIntervalSeconds = Int("NUT_PollIntervalMsec", 1000) / 1000.0,
            AutoReconnect = Bool("NUT_AutoReconnect", false),
        };
        ups.Password = NullIfEmpty(Get("NUT_Password"));
        settings.Ups.Add(ups);

        settings.Power.BatteryChargeFloorPercent = Int("PW_BattChrgFloor", 30);
        settings.Power.RuntimeFloorSeconds = Int("PW_RuntimeFloor", 120);
        settings.Power.Immediate = Bool("PW_Immediate", false);
        settings.Power.RespectForcedShutdown = Bool("PW_RespectFSD", false);
        settings.Power.Action = Int("PW_StopType", 0) switch
        {
            1 => PowerAction.Sleep,
            2 => PowerAction.Hibernate,
            _ => PowerAction.Shutdown,
        };
        settings.Power.CountdownSeconds = Int("PW_StopDelaySec", 15);
        settings.Power.AllowExtension = Bool("PW_UserExtendStopTimer", false);
        settings.Power.ExtensionSeconds = Int("PW_ExtendDelaySec", 15);

        var d = settings.Display;
        d.InputVoltageMin = Int("CAL_VoltInMin", d.InputVoltageMin);
        d.InputVoltageMax = Int("CAL_VoltInMax", d.InputVoltageMax);
        d.FrequencyMin = Int("CAL_FreqInMin", d.FrequencyMin);
        d.FrequencyMax = Int("CAL_FreqInMax", d.FrequencyMax);
        d.OutputVoltageMin = Int("CAL_VoltOutMin", d.OutputVoltageMin);
        d.OutputVoltageMax = Int("CAL_VoltOutMax", d.OutputVoltageMax);
        d.BatteryVoltageMin = Int("CAL_BattVMin", d.BatteryVoltageMin);
        d.BatteryVoltageMax = Int("CAL_BattVMax", d.BatteryVoltageMax);

        // Keep a user's hand-tuned gauges; otherwise let the new auto-scaling pick ranges.
        var defaults = new DisplaySettings();
        d.AutoScaleGauges = d.InputVoltageMin == defaults.InputVoltageMin && d.InputVoltageMax == defaults.InputVoltageMax
            && d.FrequencyMin == defaults.FrequencyMin && d.FrequencyMax == defaults.FrequencyMax
            && d.OutputVoltageMin == defaults.OutputVoltageMin && d.OutputVoltageMax == defaults.OutputVoltageMax
            && d.BatteryVoltageMin == defaults.BatteryVoltageMin && d.BatteryVoltageMax == defaults.BatteryVoltageMax;

        settings.General.StartWithWindows = Bool("StartWithWindows", false);
        settings.General.CloseToTray = Bool("CloseToTray", false);
        settings.General.MinimizeToTray = Bool("MinimizeToTray", false);
        settings.General.StartMinimized = Bool("MinimizeOnStart", false);

        settings.Logging.LogToFile = Bool("LG_LogToFile", settings.Logging.LogToFile);
        settings.Logging.MinimumLevel = Int("LG_LogLevel", 0) switch
        {
            1 => LogLevel.Warning,
            2 => LogLevel.Error,
            3 => LogLevel.Debug,
            _ => LogLevel.Information,
        };

        settings.Updates.CheckOnStartup = Bool("UP_CheckAtStart", false);
        settings.Updates.IncludePrereleases = Int("UP_Branch", 0) == 1;

        return settings.Normalize();

        string? Get(string key) => values.TryGetValue(key, out var v) ? v : null;
        int Int(string key, int fallback) =>
            int.TryParse(Get(key), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : fallback;
        bool Bool(string key, bool fallback) => bool.TryParse(Get(key), out var v) ? v : fallback;
        static string? NullIfEmpty(string? s) => string.IsNullOrEmpty(s) ? null : s;
    }
}
