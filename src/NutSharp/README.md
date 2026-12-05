# NutSharp

An async .NET client for the [Network UPS Tools](https://networkupstools.org/) (NUT) network protocol: the one `upsd` speaks on port 3493.

- Lists UPSes, variables, writable variables, instant commands and logged-in clients.
- Reads variables with their descriptions and types, enumerated values and ranges.
- Logs in, sets variables and runs instant commands, with NUT 2.8's tracking to learn whether the driver carried them out.
- `LOGIN`, so a primary `upsmon` waits for your client during a forced shutdown.
- STARTTLS, with certificate pinning by SHA-256 for a self-signed `upsd` certificate.
- Quotes arguments, and refuses line breaks in them, so a value can't smuggle in a second command.
- Limits on line length, list size and how long each reply may take, so a broken or hostile server can't hang or flood it.
- `ups.status` parsed into flags.
- No dependencies and no Windows-only code. Targets .NET 8 and .NET 10.

It is the protocol layer of [WinNUT-ng](https://github.com/dmang-dev/winnut-ng), a Windows NUT client, and is tested there against an in-process fake `upsd`.

## Example

```csharp
using NutSharp;

await using var nut = await NutClient.ConnectAsync(new NutClientOptions { Host = "nas.local" });

foreach (var ups in await nut.ListUpsAsync())
{
    var vars = await nut.ListVariablesAsync(ups.Name);
    var status = UpsStatus.Parse(vars.GetValueOrDefault("ups.status"));
    Console.WriteLine($"{ups.Name}: {status} ({vars.GetValueOrDefault("battery.charge")} %)");
    if (status.Has(UpsStatusCodes.OnBattery))
    {
        Console.WriteLine("  on battery");
    }
}
```

Running a command needs a user in `upsd.users` with `instcmds` for it:

```csharp
await nut.AuthenticateAsync("admin", "secret");
var tracked = await nut.SetTrackingAsync(true);
var id = await nut.RunCommandAsync("myups", "test.battery.start.quick");
if (tracked && id is not null)
{
    await Task.Delay(TimeSpan.FromSeconds(2));
    Console.WriteLine(await nut.GetTrackingStatusAsync(id)); // Pending, Success, Failed or Unknown
}
```

An encrypted connection, trusting one self-signed certificate:

```csharp
var options = new NutClientOptions
{
    Host = "nas.local",
    Tls = NutTlsMode.Required,
    PinnedCertificateSha256 = "3F:9A:…",
};
```

## Errors

- `NutException`: upsd answered `ERR …` (see `Code`, such as `NutErrorCode.AccessDenied` or `DataStale`), or with something that doesn't fit the protocol (`ProtocolViolation`).
- `TimeoutException`: no connection, or no reply, in time. A timed-out connection is not used again: `IsConnected` turns false and every later call throws. Dispose the client and connect again.
- `IOException` or `SocketException`: the connection failed or was closed.

One client is one TCP connection. It is safe to use from several threads; commands are sent one at a time.

## Licence

GPL-3.0-or-later, like WinNUT-ng.

## Versions

Semantic versioning: a breaking change to the public API raises the major version.

- **1.0.0**: first release.
