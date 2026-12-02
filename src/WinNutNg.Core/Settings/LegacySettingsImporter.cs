using System.Globalization;
using System.Xml;
using System.Xml.Linq;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;
using WinNutNg.Core.Platform;

namespace WinNutNg.Core.Settings;

/// <summary>Imports settings from WinNUT-Client 2.x (the VB.NET app), including its DPAPI-protected credentials.</summary>
public static class LegacySettingsImporter
{
    private const string PlaceholderHost = "nutserver host";

    /// <summary>Where 2.2 and older kept their settings, one subkey per section.</summary>
    private const string RegistryRoot = @"SOFTWARE\WinNUT";

    /// <summary>2.2 registry value names and the 2.3 <c>user.config</c> names they became (from upstream's UpgradableParams).</summary>
    private static readonly Dictionary<string, string> RegistryNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["ServerAddress"] = "NUT_ServerAddress",
        ["Port"] = "NUT_ServerPort",
        ["UPSName"] = "NUT_UPSName",
        ["Delay"] = "NUT_PollIntervalMsec",
        ["NutLogin"] = "NUT_Username",
        ["NutPassword"] = "NUT_Password",
        ["AutoReconnect"] = "NUT_AutoReconnect",
        ["MinInputVoltage"] = "CAL_VoltInMin",
        ["MaxInputVoltage"] = "CAL_VoltInMax",
        ["MinInputFrequency"] = "CAL_FreqInMin",
        ["MaxInputFrequency"] = "CAL_FreqInMax",
        ["MinOutputVoltage"] = "CAL_VoltOutMin",
        ["MaxOutputVoltage"] = "CAL_VoltOutMax",
        ["MinBattVoltage"] = "CAL_BattVMin",
        ["MaxBattVoltage"] = "CAL_BattVMax",
        ["MinimizeToTray"] = "MinimizeToTray",
        ["MinimizeOnStart"] = "MinimizeOnStart",
        ["CloseToTray"] = "CloseToTray",
        ["StartWithWindows"] = "StartWithWindows",
        ["UseLogFile"] = "LG_LogToFile",
        ["Log Level"] = "LG_LogLevel",
        ["ShutdownLimitBatteryCharge"] = "PW_BattChrgFloor",
        ["ShutdownLimitUPSRemainTime"] = "PW_RuntimeFloor",
        ["ImmediateStopAction"] = "PW_Immediate",
        ["Follow_FSD"] = "PW_RespectFSD",
        ["TypeOfStop"] = "PW_StopType",
        ["DelayToShutdown"] = "PW_StopDelaySec",
        ["AllowExtendedShutdownDelay"] = "PW_UserExtendStopTimer",
        ["ExtendedShutdownDelay"] = "PW_ExtendDelaySec",
        ["VerifyUpdateAtStart"] = "UP_CheckAtStart",
        ["StableOrDevBranch"] = "UP_Branch",
    };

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

        return FromValues(values);
    }

    /// <summary>
    /// Imports the settings of WinNUT-Client 2.2 and older from <c>HKCU\SOFTWARE\WinNUT</c>. Returns null if there are
    /// none, or they never had a server configured.
    /// </summary>
    public static AppSettings? ImportRegistry()
    {
        using var root = Registry.CurrentUser.OpenSubKey(RegistryRoot);
        if (root is null)
        {
            return null;
        }

        var values = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        foreach (var section in root.GetSubKeyNames())
        {
            using var key = root.OpenSubKey(section);
            if (key is null)
            {
                continue;
            }

            foreach (var name in key.GetValueNames())
            {
                values[name] = key.GetValue(name);
            }
        }

        return FromRegistryValues(values);
    }

    /// <summary>Converts 2.2 registry values (section subkeys flattened; names are unique across them).</summary>
    internal static AppSettings? FromRegistryValues(IReadOnlyDictionary<string, object?> registryValues)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (oldName, value) in registryValues)
        {
            if (!RegistryNames.TryGetValue(oldName, out var newName) || value is null)
            {
                continue;
            }

            var text = Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty;

            // Credentials were DPAPI-protected strings, or plain text in early versions: upstream tries both too.
            values[newName] = oldName is "NutLogin" or "NutPassword" ? SecretProtector.UnprotectLegacy(text) : text;
        }

        return FromValues(values);
    }

    private static AppSettings? FromValues(Dictionary<string, string> values)
    {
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
        bool Bool(string key, bool fallback) => Get(key) switch
        {
            { } s when bool.TryParse(s, out var v) => v,
            "1" => true,
            "0" => false,
            _ => fallback,
        };
        static string? NullIfEmpty(string? s) => string.IsNullOrEmpty(s) ? null : s;
    }
}
