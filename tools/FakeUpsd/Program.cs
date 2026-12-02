// A pretend upsd for trying WinNUT-ng without a UPS. Serves two simulated UPSes and lets you pull the plug.
//
//   dotnet run --project tools/FakeUpsd -- [--port 3493] [--user mon --password secret] [--tls]
//                                           [--outage-after 20] [--restore-after 60] [--drain 2]
//
// While running, type: ol | ob | lb | fsd | charge <n> | load <n> | stale | fresh | drop | quit

using System.Globalization;
using WinNutNg.Testing;

var port = 3493;
string? user = null, password = null;
var tls = false;
var outageAfter = -1;
var restoreAfter = -1;
var drainPerSecond = 2.0;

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
        default:
            Console.Error.WriteLine($"Unknown argument {args[i]}");
            return 2;
    }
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
rack.Set("ups.mfr", "EATON").Set("device.mfr", "EATON").Set("ups.load", "41").Set("battery.runtime", "1380")
    .Set("ups.realpower", "512").Set("ups.serial", "G355K31234");
server.Start();

Console.WriteLine($"FakeUpsd listening on 127.0.0.1:{server.Port} (UPS names: ups, rack){(tls ? " with STARTTLS" : string.Empty)}");
if (tls)
{
    Console.WriteLine($"Certificate SHA-256: {server.Certificate!.GetCertHashString(System.Security.Cryptography.HashAlgorithmName.SHA256)}");
}

Console.WriteLine("Commands: ol | ob | lb | fsd | charge <n> | load <n> | stale | fresh | drop | quit");

var onBattery = false;
var forcedLowBattery = false;
var fsd = false;
var charge = 100.0;
var load = 23.0;
var random = new Random(42);
var started = DateTime.UtcNow;
using var cts = new CancellationTokenSource();

var simulation = Task.Run(async () =>
{
    while (!cts.IsCancellationRequested)
    {
        if (outageAfter >= 0 && !onBattery && (DateTime.UtcNow - started).TotalSeconds >= outageAfter)
        {
            outageAfter = -1;
            onBattery = true;
            Console.WriteLine("[sim] Power cut: UPS on battery.");
        }

        if (restoreAfter >= 0 && onBattery && (DateTime.UtcNow - started).TotalSeconds >= restoreAfter)
        {
            restoreAfter = -1;
            onBattery = false;
            forcedLowBattery = false;
            Console.WriteLine("[sim] Power restored.");
        }

        charge = onBattery ? Math.Max(0, charge - drainPerSecond) : Math.Min(100, charge + 0.5);
        load = Math.Clamp(load + ((random.NextDouble() - 0.5) * 1.5), 15, 35);
        var lowBattery = forcedLowBattery || (onBattery && charge <= 10);
        var status = onBattery ? "OB DISCHRG" : charge < 100 ? "OL CHRG" : "OL";
        if (lowBattery)
        {
            status += " LB";
        }

        if (fsd)
        {
            status += " FSD";
        }

        var runtime = (int)(charge / 100 * 2460 * (23 / load));
        office.Set("ups.status", status)
            .Set("battery.charge", charge.ToString("0", CultureInfo.InvariantCulture))
            .Set("battery.runtime", runtime.ToString(CultureInfo.InvariantCulture))
            .Set("battery.voltage", (24 + (charge / 100 * 3.4) - (onBattery ? 1.1 : 0)).ToString("0.0", CultureInfo.InvariantCulture))
            .Set("ups.load", load.ToString("0", CultureInfo.InvariantCulture))
            .Set("input.voltage", onBattery ? "0.0" : (230 + ((random.NextDouble() - 0.5) * 4)).ToString("0.0", CultureInfo.InvariantCulture))
            .Set("input.frequency", onBattery ? "0.0" : (50 + ((random.NextDouble() - 0.5) * 0.2)).ToString("0.0", CultureInfo.InvariantCulture))
            .Set("output.voltage", (230 + ((random.NextDouble() - 0.5) * 2)).ToString("0.0", CultureInfo.InvariantCulture));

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
    var parts = line.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
    if (parts.Length == 0)
    {
        continue;
    }

    switch (parts[0].ToLowerInvariant())
    {
        case "ol": onBattery = false; forcedLowBattery = false; fsd = false; break;
        case "ob": onBattery = true; break;
        case "lb": forcedLowBattery = true; break;
        case "fsd": fsd = true; break;
        case "charge" when parts.Length > 1: charge = double.Parse(parts[1], CultureInfo.InvariantCulture); break;
        case "load" when parts.Length > 1: load = double.Parse(parts[1], CultureInfo.InvariantCulture); break;
        case "stale": office.DataStale = true; break;
        case "fresh": office.DataStale = false; break;
        case "drop": server.DropAllConnections(); break;
        case "quit": cts.Cancel(); break;
        default: Console.WriteLine("?"); continue;
    }

    Console.WriteLine($"[sim] {line.Trim()} → status {office["ups.status"]}, charge {office["battery.charge"]} %");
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
