// A pretend upsd for trying WinNUT-ng without a UPS. Serves two simulated UPSes and lets you pull the plug.
//
//   dotnet run --project tools/FakeUpsd -- [--port 3493] [--user mon --password secret] [--tls]
//                                           [--outage-after 20] [--restore-after 60] [--drain 2] [--script file]
//
// While running, type: [ups|rack] ol | ob | lb | fsd | charge <n> | load <n> | stale | fresh, or drop | quit.
// Without a UPS name a command goes to "ups". A script holds the same commands, each after the seconds since start at
// which to run it ("30 rack ob"); # starts a comment.

using System.Globalization;
using WinNutNg.Testing;

var port = 3493;
string? user = null, password = null;
var tls = false;
var outageAfter = -1;
var restoreAfter = -1;
var drainPerSecond = 2.0;
string? scriptPath = null;

for (var i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--port": port = int.Parse(args[++i], CultureInfo.InvariantCulture); break;
        case "--user": user = args[++i]; break;
        case "--password": password = args[++i]; break;
        case "--tls": tls = true; break;
        case "--outage-after": outageAfter = int.Parse(args[++i], CultureInfo.InvariantCulture); break;
        case "--restore-after": restoreAfter = int.Parse(args[++i], CultureInfo.InvariantCulture); break;
        case "--drain": drainPerSecond = double.Parse(args[++i], CultureInfo.InvariantCulture); break;
        case "--script": scriptPath = args[++i]; break;
        default:
            Console.Error.WriteLine($"Unknown argument {args[i]}");
            return 2;
    }
}

var script = new List<(double At, string Command)>();
if (scriptPath is not null)
{
    foreach (var raw in File.ReadAllLines(scriptPath))
    {
        var text = raw.Split('#', 2)[0].Trim();
        if (text.Length == 0)
        {
            continue;
        }

        var parts = text.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2 || !double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var at))
        {
            Console.Error.WriteLine($"{scriptPath}: expected \"<seconds> <command>\", got \"{raw}\"");
            return 2;
        }

        script.Add((at, parts[1].Trim()));
    }

    script.Sort((a, b) => a.At.CompareTo(b.At));
}

await using var server = new FakeNutServer(port)
{
    Username = user,
    Password = password,
    Certificate = tls ? FakeNutServer.CreateSelfSignedCertificate() : null,
    Log = Environment.GetEnvironmentVariable("FAKEUPSD_VERBOSE") == "1" ? Console.WriteLine : null,
};
var office = server.AddUps("ups", "Office UPS").WithTypicalVariables();
var rack = server.AddUps("rack", "Network rack").WithTypicalVariables("Eaton 5P 1550i");
rack.Set("ups.mfr", "EATON").Set("device.mfr", "EATON").Set("ups.serial", "G355K31234");
var upses = new Dictionary<string, SimulatedUps>(StringComparer.OrdinalIgnoreCase)
{
    ["ups"] = new(office, load: 23, fullRuntime: 2460, watts: null),
    ["rack"] = new(rack, load: 41, fullRuntime: 1380, watts: 1250),
};
server.Start();

Console.WriteLine($"FakeUpsd listening on 127.0.0.1:{server.Port} (UPS names: ups, rack){(tls ? " with STARTTLS" : string.Empty)}");
if (tls)
{
    Console.WriteLine($"Certificate SHA-256: {server.Certificate!.GetCertHashString(System.Security.Cryptography.HashAlgorithmName.SHA256)}");
}

Console.WriteLine("Commands: [ups|rack] ol | ob | lb | fsd | charge <n> | load <n> | stale | fresh, or drop | quit");

var random = new Random(42);
var started = DateTime.UtcNow;
var sync = new object();
using var cts = new CancellationTokenSource();

var simulation = Task.Run(async () =>
{
    while (!cts.IsCancellationRequested)
    {
        lock (sync)
        {
            var elapsed = (DateTime.UtcNow - started).TotalSeconds;
            if (outageAfter >= 0 && elapsed >= outageAfter)
            {
                outageAfter = -1;
                Run("ups ob");
                Run("rack ob");
                Console.WriteLine("[sim] Power cut: both UPSes on battery.");
            }

            if (restoreAfter >= 0 && elapsed >= restoreAfter)
            {
                restoreAfter = -1;
                Run("ups ol");
                Run("rack ol");
                Console.WriteLine("[sim] Power restored.");
            }

            while (script.Count > 0 && script[0].At <= elapsed)
            {
                var command = script[0].Command;
                script.RemoveAt(0);
                Run(command);
            }

            foreach (var ups in upses.Values)
            {
                ups.Step(drainPerSecond, random);
            }
        }

        try
        {
            await Task.Delay(1000, cts.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }
    }
});

string? line;
while ((line = Console.ReadLine()) is not null)
{
    if (line.Trim().Length == 0)
    {
        continue;
    }

    lock (sync)
    {
        Run(line);
    }

    if (cts.IsCancellationRequested)
    {
        break;
    }
}

// stdin closed (e.g. started in the background): keep serving until killed or told to quit.
if (!cts.IsCancellationRequested)
{
    await simulation;
}

await cts.CancelAsync();
await simulation;
return 0;

void Run(string text)
{
    var parts = text.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
    switch (parts[0].ToLowerInvariant())
    {
        case "drop":
            server.DropAllConnections();
            Console.WriteLine("[sim] drop -> all connections dropped");
            return;
        case "quit":
            cts.Cancel();
            return;
    }

    var target = upses.TryGetValue(parts[0], out var named) ? named : upses["ups"];
    var rest = named is null ? parts : parts[1..];
    if (rest.Length == 0 || !target.Apply(rest))
    {
        Console.WriteLine($"? {text.Trim()}");
        return;
    }

    target.Step(0, random);
    Console.WriteLine($"[sim] {text.Trim()} -> {target.Ups.Name}: status {target.Ups["ups.status"]}, charge {target.Ups["battery.charge"]} %");
}

internal sealed class SimulatedUps(FakeUps ups, double load, int fullRuntime, int? watts)
{
    private readonly double _baseLoad = load;
    private bool _onBattery;
    private bool _forcedLowBattery;
    private bool _fsd;
    private double _charge = 100;
    private double _load = load;

    public FakeUps Ups { get; } = ups;

    public bool Apply(string[] command)
    {
        switch (command[0].ToLowerInvariant())
        {
            case "ol": _onBattery = false; _forcedLowBattery = false; _fsd = false; return true;
            case "ob": _onBattery = true; return true;
            case "lb": _forcedLowBattery = true; return true;
            case "fsd": _fsd = true; return true;
            case "charge" when command.Length > 1: _charge = double.Parse(command[1], CultureInfo.InvariantCulture); return true;
            case "load" when command.Length > 1: _load = double.Parse(command[1], CultureInfo.InvariantCulture); return true;
            case "stale": Ups.DataStale = true; return true;
            case "fresh": Ups.DataStale = false; return true;
            default: return false;
        }
    }

    public void Step(double drainPerSecond, Random random)
    {
        _charge = _onBattery ? Math.Max(0, _charge - drainPerSecond) : Math.Min(100, _charge + (drainPerSecond > 0 ? 0.5 : 0));
        if (drainPerSecond > 0)
        {
            _load = Math.Clamp(_load + ((random.NextDouble() - 0.5) * 1.5), _baseLoad * 0.65, _baseLoad * 1.5);
        }

        var status = _onBattery ? "OB DISCHRG" : _charge < 100 ? "OL CHRG" : "OL";
        if (_forcedLowBattery || (_onBattery && _charge <= 10))
        {
            status += " LB";
        }

        if (_fsd)
        {
            status += " FSD";
        }

        var runtime = (int)(_charge / 100 * fullRuntime * (_baseLoad / _load));
        Ups.Set("ups.status", status)
            .Set("battery.charge", _charge.ToString("0", CultureInfo.InvariantCulture))
            .Set("battery.runtime", runtime.ToString(CultureInfo.InvariantCulture))
            .Set("battery.voltage", (24 + (_charge / 100 * 3.4) - (_onBattery ? 1.1 : 0)).ToString("0.0", CultureInfo.InvariantCulture))
            .Set("ups.load", _load.ToString("0", CultureInfo.InvariantCulture))
            .Set("input.voltage", _onBattery ? "0.0" : (230 + ((random.NextDouble() - 0.5) * 4)).ToString("0.0", CultureInfo.InvariantCulture))
            .Set("input.frequency", _onBattery ? "0.0" : (50 + ((random.NextDouble() - 0.5) * 0.2)).ToString("0.0", CultureInfo.InvariantCulture))
            .Set("output.voltage", (230 + ((random.NextDouble() - 0.5) * 2)).ToString("0.0", CultureInfo.InvariantCulture));
        if (watts is { } w)
        {
            Ups.Set("ups.realpower", (w * _load / 100).ToString("0", CultureInfo.InvariantCulture));
        }
    }
}
