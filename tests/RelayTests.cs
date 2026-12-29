using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using Xunit;

public sealed class RelayTests : IDisposable
{
    readonly string folder = Directory.CreateTempSubdirectory("RelayTests").FullName;
    public void Dispose() => Directory.Delete(folder, true);

    [Fact]
    public void StagingAndMissingIndexKeepCurrentDownload()
    {
        var main = Directory.CreateDirectory(Path.Combine(folder, "steamapps")).FullName;
        var other = Directory.CreateDirectory(Path.Combine(folder, "second", "steamapps")).FullName;
        var logs = Directory.CreateDirectory(Path.Combine(folder, "logs")).FullName;
        var manifest = Path.Combine(other, "appmanifest_42.acf");
        var index = Path.Combine(main, "libraryfolders.vdf");
        File.WriteAllText(index, "\"libraryfolders\" { \"path\" \"" + Path.GetDirectoryName(other) + "\" }");
        string valid = "\"AppState\" {\"appid\" \"42\" \"name\" \"Example\" \"StateFlags\" \"1042\" \"BytesToDownload\" \"5000000000\" \"BytesDownloaded\" \"100\"}";
        File.WriteAllText(manifest, valid);
        var log = Path.Combine(logs, "content_log.txt");
        string Line(int seconds, string entry) => $"[{DateTime.Now.AddSeconds(-seconds):yyyy-MM-dd HH:mm:ss}] {entry}\n";
        File.WriteAllText(log, Line(80, "AppID 42 update started : download 100/5000000000") + Line(60, "Current download rate: 10 Mbps"));
        var scanner = new Steam();
        var before = scanner.Scan(folder).Single();
        Assert.True(before.estimated);
        File.Delete(index);
        File.AppendAllText(log, Line(0, "AppID 42 App update changed : Running Update,Staging,"));
        var staged = scanner.Scan(folder).Single();
        Assert.Equal(Phase.Installing, staged.Phase);
        Assert.True(staged.downloaded >= before.downloaded);
        Assert.Contains("libraryfolders", scanner.Warning);
        File.AppendAllText(log, Line(0, "AppID 42 App update changed : Running Update,Downloading,Staging,") + Line(0, "Current download rate: 66.524 Mbps"));
        Assert.Equal(Phase.Downloading, scanner.Scan(folder).Single().Phase);
        Assert.Equal(8.3155, scanner.rate, 4);
        Assert.Equal(scanner.rate, scanner.samples.Last());
        scanner.Scan(folder);
        Assert.Equal(2, scanner.samples.Length);
        File.WriteAllText(manifest, "{");
        File.WriteAllText(Path.Combine(main, "appmanifest_43.acf"), valid.Replace("42\"", "43\""));
        var partial = scanner.Scan(folder);
        Assert.Equal(2, partial.Count);
        Assert.Single(partial, g => g.stale);
        File.WriteAllText(manifest, valid);
        File.WriteAllText(log, Line(1, "Current download rate: 55 Mbps"));
        Assert.All(scanner.Scan(folder), g => Assert.False(g.stale));
        Assert.Equal(0, scanner.rate);
    }

    [Fact]
    public void DetectionPrefersFirstValidInstallationAndSkipsMissingFolders()
    {
        var other = Path.Combine(folder, "second");
        Directory.CreateDirectory(Path.Combine(other, "steamapps"));
        Assert.Equal(other, Settings.FindSteam(null, "", "relative", folder, other));
        Directory.CreateDirectory(Path.Combine(folder, "steamapps"));
        Assert.Equal(folder, Settings.FindSteam(folder.Replace('\\', '/') + "/", other));
        Assert.Empty(Settings.FindSteam(null, "relative", Path.Combine(folder, "missing")));
    }

    [Fact]
    public void SavedSteamPathSurvivesEvenWhenDriveIsUnavailable()
    {
        var file = Path.Combine(folder, "settings.json");
        var selected = Path.Combine(folder, "offline");
        new Settings { root = selected }.Save(file);
        Assert.Equal(selected, Settings.Restore(file, out _).root);
    }

    [Fact]
    public void BadPrimaryDoesNotDestroyBackup()
    {
        var path = Path.Combine(folder, "settings.json");
        var settings = new Settings { root = folder, host = "localhost", user = "sample" }.WithPassword("fixture");
        settings.Save(path);
        (settings with { host = "" }).Save(path);
        File.WriteAllText(path, "{");
        var recovered = Settings.Restore(path, out var warning);
        Assert.NotEmpty(warning);
        Assert.Empty(recovered.host);
        recovered.Save(path);
        Assert.Equal("fixture", Settings.Load(path + ".bak").Password());
        Assert.Equal("{", File.ReadAllText(path + ".damaged"));
        Assert.Equal(settings.Installation, Settings.Load(path).Installation);
    }

    [Fact]
    public void ExistingDeviceKeepsDiscoveryIds()
    {
        var path = Path.Combine(folder, "settings.json");
        File.WriteAllText(path, JsonSerializer.Serialize(new { host = "localhost", port = 1883, root = folder }));
        var prior = Settings.Restore(path, out _);
        var expected = "steam_" + System.Text.RegularExpressions.Regex.Replace(Environment.MachineName.ToLowerInvariant(), "[^a-z0-9_]", "_");
        Assert.Equal(expected, prior.DeviceId);
        Assert.Equal(prior.Installation, Settings.Load(path).Installation);
        Assert.NotEqual(new Settings().DeviceId, new Settings().DeviceId);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, true)]
    [InlineData(65535, true)]
    [InlineData(65536, false)]
    public void PortLimits(int port, bool valid) => Assert.Equal(valid, new Settings { root = folder, port = port }.Validate() == null);

    internal static Snapshot Data(long done) => new([new Game(42, "Sample", Phase.Downloading, 1000, done, true)], 10, 1, [], "", DateTime.Now);
    [Fact]
    public void SpeedSensorReportsMegabytesPerSecond()
    {
        var ha = new HomeAssistant(new Settings());
        var sensor = ha.Discovery().Single(x => x.Topic.EndsWith("/speed/config"));
        using var config = JsonDocument.Parse(sensor.Payload);
        Assert.Equal("MB/s", config.RootElement.GetProperty("unit_of_measurement").GetString());
        var state = ha.Changes(Data(100) with { Rate = 1.25 }, false, 0).Single(x => x.Topic.EndsWith("/state"));
        using var payload = JsonDocument.Parse(state.Payload);
        Assert.Equal(1.25, payload.RootElement.GetProperty("speed").GetDouble());
    }

    [Fact]
    public void AttributeTrafficIsBoundedAndStateStaysFresh()
    {
        var ha = new HomeAssistant(new Settings());
        var first = ha.Changes(Data(100), false, 0).ToArray();
        Assert.Equal(3, first.Length);
        Assert.Empty(ha.Changes(Data(100), false, 10000));
        Assert.EndsWith("/state", ha.Changes(Data(200), false, 59999).Single().Topic);
        Assert.EndsWith("/queue", ha.Changes(Data(200), false, 60000).Single().Topic);
        var idle = ha.Changes(Data(0) with { Games = [], Rate = 0 }, false, 61000).ToArray();
        Assert.Equal(2, idle.Length);
        Assert.Equal("Idle", JsonDocument.Parse(idle[1].Payload).RootElement.GetProperty("status").GetString());
        Assert.Equal("offline", ha.Changes(null, false, 62000).Single().Payload);
    }
}
