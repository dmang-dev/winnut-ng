using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using WinNutNg.Core.Settings;
using WinNutNg.Core.Updates;

namespace WinNutNg.Core.Tests;

public sealed class UpdatePackageTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "winnutng-update-" + Guid.NewGuid().ToString("N"));
    private readonly TestSigner _signer = new();

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }

    private const string ReleaseJson = """
        [
          {
            "tag_name": "v3.2.0", "name": "WinNUT-ng 3.2.0", "html_url": "https://example.test/320", "prerelease": false, "draft": false,
            "assets": [
              { "name": "WinNUT-ng-3.2.0-x64.msi", "browser_download_url": "https://example.test/x64.msi", "size": 10,
                "digest": "sha256:9895D8E2C6A8724541044FC2C9A9CD9CD0C79034F6541952CD49281D801D699A" },
              { "name": "WinNUT-ng-3.2.0-arm64-portable.zip", "browser_download_url": "https://example.test/arm64.zip", "size": 20, "digest": null },
              { "name": "notes.txt", "browser_download_url": "https://example.test/notes.txt", "size": 1, "digest": "md5:abc" }
            ]
          }
        ]
        """;

    [Fact]
    public async Task The_update_check_returns_the_files_and_their_SHA256()
    {
        using var http = new HttpClient(new Handler(_ => Json(ReleaseJson)));
        var update = await new UpdateChecker(http, "owner/repo").CheckAsync("3.1.0", includePrereleases: false);

        Assert.NotNull(update);
        Assert.Equal(3, update.Assets.Count);
        Assert.Equal("9895d8e2c6a8724541044fc2c9a9cd9cd0c79034f6541952cd49281d801d699a", update.Assets[0].Sha256);
        Assert.Null(update.Assets[1].Sha256);
        Assert.Null(update.Assets[2].Sha256); // Not a SHA-256 digest.
    }

    [Theory]
    [InlineData(@"C:\Program Files\WinNUT-ng\WinNUT-ng.exe", @"C:\Program Files\WinNUT-ng\WinNUT-ng.exe", false, InstallKind.Msi)]
    [InlineData(@"C:\Program Files\WinNUT-ng\WinNUT-ng.exe", @"c:\program files\winnut-ng\WINNUT-NG.EXE", true, InstallKind.Chocolatey)]
    [InlineData(@"D:\Tools\WinNUT-ng\WinNUT-ng.exe", @"C:\Program Files\WinNUT-ng\WinNUT-ng.exe", false, InstallKind.Portable)]
    [InlineData(@"D:\Tools\WinNUT-ng\WinNUT-ng.exe", null, true, InstallKind.Portable)]
    [InlineData(@"C:\Users\pat\scoop\apps\winnut-ng\current\WinNUT-ng.exe", null, false, InstallKind.Scoop)]
    [InlineData(@"C:\ProgramData\scoop\apps\winnut-ng\3.1.0\WinNUT-ng.exe", null, false, InstallKind.Scoop)]
    [InlineData(@"C:\Users\pat\scoop\apps\winnut-ng-old\current\WinNUT-ng.exe", null, false, InstallKind.Portable)]
    public void Tells_the_kinds_of_install_apart(string exe, string? msiExe, bool chocolatey, InstallKind expected)
    {
        Assert.Equal(expected, UpdatePackage.Detect(exe, msiExe, chocolatey, [@"C:\Users\pat\scoop", null, @"C:\ProgramData\scoop"]));
    }

    [Fact]
    public void Package_managers_update_with_their_own_command()
    {
        Assert.Equal("scoop update winnut-ng", UpdatePackage.PackageManagerCommand(InstallKind.Scoop));
        Assert.Equal("choco upgrade winnut-ng", UpdatePackage.PackageManagerCommand(InstallKind.Chocolatey));
        Assert.Null(UpdatePackage.PackageManagerCommand(InstallKind.Msi));
        Assert.Null(UpdatePackage.PackageManagerCommand(InstallKind.Portable));
    }

    [Fact]
    public void Picks_the_file_for_the_kind_of_install_and_the_architecture()
    {
        var update = Update(
            Asset("WinNUT-ng-3.2.0-x64.msi"), Asset("WinNUT-ng-3.2.0-arm64.msi"),
            Asset("WinNUT-ng-3.2.0-x64-portable.zip"), Asset("WinNUT-ng-3.2.0-arm64-portable.zip"));

        Assert.Equal("WinNUT-ng-3.2.0-x64.msi", UpdatePackage.PickAsset(update, InstallKind.Msi, Architecture.X64)?.Name);
        Assert.Equal("WinNUT-ng-3.2.0-arm64.msi", UpdatePackage.PickAsset(update, InstallKind.Msi, Architecture.Arm64)?.Name);
        Assert.Equal("WinNUT-ng-3.2.0-arm64-portable.zip", UpdatePackage.PickAsset(update, InstallKind.Portable, Architecture.Arm64)?.Name);
        Assert.Null(UpdatePackage.PickAsset(update, InstallKind.Scoop, Architecture.X64));
        Assert.Null(UpdatePackage.PickAsset(Update(Asset("WinNUT-ng-3.2.0-x64.msi")), InstallKind.Portable, Architecture.X64));
    }

    [Fact]
    public async Task Downloads_a_file_that_matches_its_signed_SHA256()
    {
        var content = Encoding.UTF8.GetBytes("the new installer");
        var release = SignedRelease(content);
        var progress = new List<double>();
        using var http = new HttpClient(release.Server());

        var download = await UpdatePackage.DownloadAsync(http, release.Update, release.Msi, _dir, new SyncProgress(progress.Add), _signer.Keys);

        Assert.Equal(content, await File.ReadAllBytesAsync(download.Path));
        Assert.Equal(Path.Combine(_dir, "WinNUT-ng-3.2.0-x64.msi"), download.Path);
        Assert.Equal(_signer.Keys[0].Fingerprint, download.Signer.Fingerprint);
        Assert.Equal(1.0, progress[^1]);
        Assert.Equal(["SHA256SUMS", "SHA256SUMS.sig", "WinNUT-ng-3.2.0-x64.msi"], release.Requested);
    }

    [Fact]
    public async Task Refuses_a_download_that_does_not_match_and_leaves_nothing_behind()
    {
        var release = SignedRelease(Encoding.UTF8.GetBytes("original"));
        release.Files["WinNUT-ng-3.2.0-x64.msi"] = Encoding.UTF8.GetBytes("swapped");
        using var http = new HttpClient(release.Server());

        var ex = await Assert.ThrowsAsync<UpdateException>(() => UpdatePackage.DownloadAsync(http, release.Update, release.Msi, _dir, keys: _signer.Keys));

        Assert.Equal(UpdateFailure.ChecksumMismatch, ex.Failure);
        Assert.Empty(Directory.GetFiles(_dir));
    }

    [Fact]
    public async Task Refuses_a_file_without_a_published_SHA256_before_downloading()
    {
        var release = SignedRelease([1]);
        var msi = release.Msi with { Sha256 = null };
        using var http = new HttpClient(release.Server());

        var ex = await Assert.ThrowsAsync<UpdateException>(() => UpdatePackage.DownloadAsync(http, release.Update, msi, _dir, keys: _signer.Keys));

        Assert.Equal(UpdateFailure.NoChecksum, ex.Failure);
        Assert.Empty(release.Requested);
    }

    [Fact]
    public async Task A_failed_download_is_an_update_failure()
    {
        var release = SignedRelease([1]);
        release.Files.Remove("WinNUT-ng-3.2.0-x64.msi");
        using var http = new HttpClient(release.Server());

        var ex = await Assert.ThrowsAsync<UpdateException>(() => UpdatePackage.DownloadAsync(http, release.Update, release.Msi, _dir, keys: _signer.Keys));

        Assert.Equal(UpdateFailure.Download, ex.Failure);
        Assert.Empty(Directory.GetFiles(_dir));
    }

    [Fact]
    public async Task Refuses_a_release_that_is_not_signed_before_downloading()
    {
        var release = SignedRelease([1], signed: false);
        using var http = new HttpClient(release.Server());

        var ex = await Assert.ThrowsAsync<UpdateException>(() => UpdatePackage.DownloadAsync(http, release.Update, release.Msi, _dir, keys: _signer.Keys));

        Assert.Equal(UpdateFailure.NotSigned, ex.Failure);
        Assert.Empty(release.Requested);
    }

    [Fact]
    public async Task Refuses_a_release_signed_by_another_key_before_downloading()
    {
        var release = SignedRelease([1]);
        using var http = new HttpClient(release.Server());

        var ex = await Assert.ThrowsAsync<UpdateException>(() =>
            UpdatePackage.DownloadAsync(http, release.Update, release.Msi, _dir, keys: new TestSigner().Keys));

        Assert.Equal(UpdateFailure.BadSignature, ex.Failure);
        Assert.DoesNotContain("WinNUT-ng-3.2.0-x64.msi", release.Requested);
    }

    [Fact]
    public async Task The_build_refuses_a_release_signed_by_a_key_it_does_not_carry()
    {
        var release = SignedRelease([1]);
        using var http = new HttpClient(release.Server());

        var ex = await Assert.ThrowsAsync<UpdateException>(() => UpdatePackage.DownloadAsync(http, release.Update, release.Msi, _dir));

        Assert.Equal(UpdateFailure.BadSignature, ex.Failure);
    }

    [Fact]
    public async Task Refuses_a_file_replaced_on_GitHub_after_it_was_signed()
    {
        // Someone with the GitHub account uploads another MSI: GitHub publishes its SHA-256, but the signed one differs.
        var release = SignedRelease(Encoding.UTF8.GetBytes("original"));
        var replaced = Encoding.UTF8.GetBytes("replaced");
        release.Files["WinNUT-ng-3.2.0-x64.msi"] = replaced;
        using var http = new HttpClient(release.Server());

        var ex = await Assert.ThrowsAsync<UpdateException>(() =>
            UpdatePackage.DownloadAsync(http, release.Update, release.Msi with { Sha256 = Sha256(replaced) }, _dir, keys: _signer.Keys));

        Assert.Equal(UpdateFailure.BadSignature, ex.Failure);
        Assert.DoesNotContain("WinNUT-ng-3.2.0-x64.msi", release.Requested);
    }

    [Fact]
    public async Task An_older_release_signature_does_not_pass_for_a_newer_release()
    {
        // 3.1.0's signed list, put on a release tagged 3.2.0 with 3.1.0's MSI renamed.
        var release = SignedRelease([1], listedAs: "WinNUT-ng-3.1.0-x64.msi");
        using var http = new HttpClient(release.Server());

        var ex = await Assert.ThrowsAsync<UpdateException>(() => UpdatePackage.DownloadAsync(http, release.Update, release.Msi, _dir, keys: _signer.Keys));

        Assert.Equal(UpdateFailure.NotSigned, ex.Failure);
        Assert.DoesNotContain("WinNUT-ng-3.2.0-x64.msi", release.Requested);
    }

    [Theory]
    [InlineData("2026-12-04 02:59", 3, null)]
    [InlineData("2026-12-04 03:00", 3, "2026-12-04 03:00")]
    [InlineData("2026-12-04 04:59", 3, "2026-12-04 03:00")]
    [InlineData("2026-12-04 05:00", 3, null)]
    [InlineData("2026-12-04 23:10", 23, "2026-12-04 23:00")]
    [InlineData("2026-12-05 00:30", 23, "2026-12-04 23:00")]
    [InlineData("2026-12-05 01:00", 23, null)]
    [InlineData("2026-12-04 00:00", 0, "2026-12-04 00:00")]
    public void The_service_installs_within_two_hours_of_the_set_hour(string now, int hour, string? expected)
    {
        var window = AutoUpdateSchedule.CurrentWindow(DateTime.Parse(now, CultureInfo.InvariantCulture), hour);
        Assert.Equal(expected is null ? null : DateTime.Parse(expected, CultureInfo.InvariantCulture), window);
    }

    [Fact]
    public void Automatic_updates_are_off_by_default_and_the_hour_is_kept_to_a_day()
    {
        Assert.False(new AppSettings().AutoUpdate.Enabled);
        Assert.Equal(23, new AppSettings { AutoUpdate = new() { Hour = 30 } }.Normalize().AutoUpdate.Hour);
        Assert.Equal(0, new AppSettings { AutoUpdate = new() { Hour = -1 } }.Normalize().AutoUpdate.Hour);
    }

    [Fact]
    public void Unpacks_the_exe_from_a_portable_zip()
    {
        Directory.CreateDirectory(_dir);
        var zipPath = Path.Combine(_dir, "portable.zip");
        using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        using (var writer = new StreamWriter(zip.CreateEntry("WinNUT-ng.exe").Open()))
        {
            writer.Write("exe");
        }

        var exe = UpdatePackage.ExtractPortableExe(zipPath, Path.Combine(_dir, "new"));

        Assert.Equal("exe", File.ReadAllText(exe));
    }

    [Fact]
    public void A_zip_without_the_exe_is_refused()
    {
        Directory.CreateDirectory(_dir);
        var zipPath = Path.Combine(_dir, "portable.zip");
        using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            zip.CreateEntry("readme.txt");
        }

        var ex = Assert.Throws<UpdateException>(() => UpdatePackage.ExtractPortableExe(zipPath, Path.Combine(_dir, "new")));
        Assert.Equal(UpdateFailure.BadPackage, ex.Failure);
    }

    /// <summary>
    /// Release 3.2.0 with <paramref name="msi"/>, and a SHA256SUMS that lists it (as <paramref name="listedAs"/>),
    /// signed by <see cref="_signer"/> unless <paramref name="signed"/> is false.
    /// </summary>
    private FakeRelease SignedRelease(byte[] msi, string listedAs = "WinNUT-ng-3.2.0-x64.msi", bool signed = true)
    {
        var sums = Encoding.UTF8.GetBytes($"{Sha256(msi)}  {listedAs}\n{new string('0', 64)}  WinNUT-ng-3.2.0-arm64.msi\n");
        var files = new Dictionary<string, byte[]> { ["WinNUT-ng-3.2.0-x64.msi"] = msi };
        var assets = new List<UpdateAsset> { Asset("WinNUT-ng-3.2.0-x64.msi", Sha256(msi)) };
        if (signed)
        {
            files["SHA256SUMS"] = sums;
            files["SHA256SUMS.sig"] = Encoding.ASCII.GetBytes(_signer.Sign(sums));
            assets.Add(Asset("SHA256SUMS", Sha256(sums)));
            assets.Add(Asset("SHA256SUMS.sig", null));
        }

        return new FakeRelease(Update([.. assets]), assets[0], files);
    }

    /// <summary>A release on a fake GitHub that serves its files by name and notes which were asked for.</summary>
    private sealed record FakeRelease(UpdateInfo Update, UpdateAsset Msi, Dictionary<string, byte[]> Files)
    {
        public List<string> Requested { get; } = [];

        public Handler Server() => new(request =>
        {
            var name = request.RequestUri!.Segments[^1];
            Requested.Add(name);
            return Files.TryGetValue(name, out var content) ? Bytes(content) : new HttpResponseMessage(HttpStatusCode.NotFound);
        });
    }

    private static UpdateInfo Update(params UpdateAsset[] assets) =>
        new("3.2.0", "WinNUT-ng 3.2.0", new Uri("https://example.test/320"), false, null) { Assets = assets };

    private static UpdateAsset Asset(string name, string? sha256 = "00") => new(name, new Uri("https://example.test/" + name), 0, sha256);

    private static string Sha256(byte[] content) => Convert.ToHexStringLower(SHA256.HashData(content));

    private static HttpResponseMessage Json(string json) => new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage Bytes(byte[] content) => new(HttpStatusCode.OK) { Content = new ByteArrayContent(content) };

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }

    /// <summary>Reports on the caller's thread, unlike <see cref="Progress{T}"/>, so the test sees every value at once.</summary>
    private sealed class SyncProgress(Action<double> report) : IProgress<double>
    {
        public void Report(double value) => report(value);
    }
}
