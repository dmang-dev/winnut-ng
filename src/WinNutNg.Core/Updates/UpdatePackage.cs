using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace WinNutNg.Core.Updates;

/// <summary>How this copy of WinNUT-ng was installed, which decides how it updates.</summary>
public enum InstallKind
{
    /// <summary>The zip, unpacked anywhere: the exe is swapped for the new one.</summary>
    Portable,

    /// <summary>The MSI, by hand or through WinGet: the new MSI upgrades it.</summary>
    Msi,

    /// <summary>Scoop: <c>scoop update winnut-ng</c>, so that Scoop keeps track of the version.</summary>
    Scoop,

    /// <summary>Chocolatey, which installs the MSI: <c>choco upgrade winnut-ng</c>, for the same reason.</summary>
    Chocolatey,
}

public static class UpdatePackage
{
    public const string ExeName = "WinNUT-ng.exe";

    /// <summary>The GitHub repository whose releases are offered.</summary>
    public const string Repository = "dmang-dev/winnut-ng";

    /// <summary>
    /// Works out the kind of install from where the exe runs. <paramref name="msiExePath"/> is where the installed MSI
    /// put the app (null if it isn't installed); <paramref name="chocolateyPackage"/> is whether Chocolatey has a
    /// winnut-ng package; <paramref name="scoopRoots"/> are the Scoop folders (per user and global).
    /// </summary>
    public static InstallKind Detect(string exePath, string? msiExePath, bool chocolateyPackage, IEnumerable<string?> scoopRoots)
    {
        ArgumentNullException.ThrowIfNull(exePath);
        ArgumentNullException.ThrowIfNull(scoopRoots);
        var exe = Path.GetFullPath(exePath);
        foreach (var root in scoopRoots.Where(r => !string.IsNullOrWhiteSpace(r)))
        {
            var apps = Path.Combine(Path.GetFullPath(root!), "apps", "winnut-ng") + Path.DirectorySeparatorChar;
            if (exe.StartsWith(apps, StringComparison.OrdinalIgnoreCase))
            {
                return InstallKind.Scoop;
            }
        }

        if (msiExePath is not null && string.Equals(exe, Path.GetFullPath(msiExePath), StringComparison.OrdinalIgnoreCase))
        {
            return chocolateyPackage ? InstallKind.Chocolatey : InstallKind.Msi;
        }

        return InstallKind.Portable;
    }

    /// <summary>The command that updates a package manager's install, or null when WinNUT-ng updates itself.</summary>
    public static string? PackageManagerCommand(InstallKind kind) => kind switch
    {
        InstallKind.Scoop => "scoop update winnut-ng",
        InstallKind.Chocolatey => "choco upgrade winnut-ng",
        _ => null,
    };

    /// <summary>
    /// The release file for this install: the MSI or the portable zip, for the architecture the app runs as (an x64
    /// app on an ARM64 PC stays x64, as it was installed). Null if the release lacks it, or for a package manager.
    /// </summary>
    public static UpdateAsset? PickAsset(UpdateInfo update, InstallKind kind, Architecture architecture)
    {
        ArgumentNullException.ThrowIfNull(update);
        var arch = architecture == Architecture.Arm64 ? "arm64" : "x64";
        var name = kind switch
        {
            InstallKind.Msi => $"WinNUT-ng-{update.Version}-{arch}.msi",
            InstallKind.Portable => $"WinNUT-ng-{update.Version}-{arch}-portable.zip",
            _ => null,
        };
        return name is null ? null : update.Assets.FirstOrDefault(a => string.Equals(a.Name, name, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Downloads <paramref name="asset"/> of <paramref name="update"/> into <paramref name="folder"/>, and checks it
    /// against the SHA-256 in the release's signed <see cref="ReleaseSignature.SumsFile"/> and the one GitHub published.
    /// Returns the file's path and the key that signed the release; throws <see cref="UpdateException"/> if the release isn't signed by one of
    /// <paramref name="keys"/> (<see cref="ReleaseSignature.TrustedKeys"/> if null) or the file doesn't match, and leaves
    /// no file behind then. The signature is checked before the file is downloaded.
    /// </summary>
    public static async Task<DownloadedUpdate> DownloadAsync(HttpClient http, UpdateInfo update, UpdateAsset asset, string folder,
        IProgress<double>? progress = null, IReadOnlyList<SignerKey>? keys = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(update);
        ArgumentNullException.ThrowIfNull(asset);
        if (asset.Sha256 is null)
        {
            throw new UpdateException(UpdateFailure.NoChecksum, $"GitHub published no SHA-256 for {asset.Name}.");
        }

        var signed = await ReleaseSignature.SignedSha256Async(http, update, asset, keys, cancellationToken).ConfigureAwait(false);
        if (!string.Equals(signed.Sha256, asset.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            // The file on GitHub was replaced after the release was signed.
            throw new UpdateException(UpdateFailure.BadSignature,
                $"{asset.Name} on GitHub isn't the file that was signed: its SHA-256 is {asset.Sha256}, the signed one {signed.Sha256}.");
        }

        if (asset.Url.Scheme != Uri.UriSchemeHttps)
        {
            throw new UpdateException(UpdateFailure.Download, $"Not an HTTPS address: {asset.Url}");
        }

        Directory.CreateDirectory(folder);
        var target = Path.Combine(folder, Path.GetFileName(asset.Name));
        var partial = target + ".part";
        try
        {
            using var response = await http.GetAsync(asset.Url, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            var total = response.Content.Headers.ContentLength ?? asset.Size;
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using (var source = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false))
            await using (var file = new FileStream(partial, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                var buffer = new byte[81920];
                long done = 0;
                int read;
                while ((read = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
                {
                    hash.AppendData(buffer, 0, read);
                    await file.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                    done += read;
                    if (total > 0)
                    {
                        progress?.Report(Math.Min(1.0, (double)done / total));
                    }
                }
            }

            var actual = Convert.ToHexStringLower(hash.GetHashAndReset());
            if (!string.Equals(actual, asset.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new UpdateException(UpdateFailure.ChecksumMismatch,
                    $"{asset.Name} doesn't match the SHA-256 GitHub published: expected {asset.Sha256}, got {actual}.");
            }

            File.Move(partial, target, overwrite: true);
            return new DownloadedUpdate(target, signed.Signer);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            throw new UpdateException(UpdateFailure.Download, ex.Message, ex);
        }
        finally
        {
            File.Delete(partial);
        }
    }

    /// <summary>Unpacks <see cref="ExeName"/> from a portable zip into <paramref name="folder"/> and returns its path.</summary>
    public static string ExtractPortableExe(string zipPath, string folder)
    {
        using var zip = ZipFile.OpenRead(zipPath);
        var entry = zip.Entries.FirstOrDefault(e => string.Equals(e.FullName, ExeName, StringComparison.OrdinalIgnoreCase))
            ?? throw new UpdateException(UpdateFailure.BadPackage, $"{Path.GetFileName(zipPath)} has no {ExeName}.");
        Directory.CreateDirectory(folder);
        var target = Path.Combine(folder, ExeName);
        entry.ExtractToFile(target, overwrite: true);
        return target;
    }
}

/// <summary>A downloaded update: where the file is, and the key that signed the release.</summary>
public sealed record DownloadedUpdate(string Path, SignerKey Signer);

/// <summary>When the service installs updates by itself (<see cref="Settings.AutoUpdateSettings"/>).</summary>
public static class AutoUpdateSchedule
{
    /// <summary>How long after the set hour the service may still install, when an outage held it back at first.</summary>
    public static readonly TimeSpan Window = TimeSpan.FromHours(2);

    /// <summary>
    /// The start of the window that <paramref name="now"/> (local time) falls in, or null outside one. A window that
    /// starts at 23:00 runs past midnight and still belongs to the day before.
    /// </summary>
    public static DateTime? CurrentWindow(DateTime now, int hour)
    {
        var start = now.Date.AddHours(Math.Clamp(hour, 0, 23));
        if (start > now)
        {
            start = start.AddDays(-1);
        }

        return now - start < Window ? start : null;
    }
}

public enum UpdateFailure
{
    Download,
    NoChecksum,
    ChecksumMismatch,
    BadPackage,

    /// <summary>The release has no signed <see cref="ReleaseSignature.SumsFile"/>, or it doesn't list the file.</summary>
    NotSigned,

    /// <summary>The signature isn't valid, isn't by a release key, or doesn't cover the file on GitHub.</summary>
    BadSignature,
}

public sealed class UpdateException : Exception
{
    public UpdateException()
    {
    }

    public UpdateException(string message)
        : base(message)
    {
    }

    public UpdateException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    public UpdateException(UpdateFailure failure, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        Failure = failure;
    }

    public UpdateFailure Failure { get; }
}
