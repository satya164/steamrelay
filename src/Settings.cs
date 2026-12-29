using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

sealed record Settings
{
    public string host { get; init; } = "";
    public string user { get; init; } = "";
    public string secret { get; init; } = "";
    public string root { get; init; } = "";

    public static Settings FirstRun() => new() { root = DetectSteam() };

    static string DetectSteam()
    {
        static string? Read(string key, string name)
        {
            try { return Microsoft.Win32.Registry.GetValue(key, name, null) as string; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                Diagnostics.Log.Record("Steam detection", e);
                return null;
            }
        }

        return FindSteam(
            Read(@"HKEY_CURRENT_USER\Software\Valve\Steam", "SteamPath"),
            Read(@"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Valve\Steam", "InstallPath"),
            Read(@"HKEY_LOCAL_MACHINE\SOFTWARE\Valve\Steam", "InstallPath"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Steam"));
    }

    internal static string FindSteam(params string?[] paths)
    {
        foreach (var path in paths)
        {
            // Only probe local drive paths from the registry during startup.
            if (path is not { Length: >= 3 } ||
                path[1] != ':' || !IsSteamFolder(path))
                continue;
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        }
        return "";
    }

    internal static bool IsSteamFolder(string path) =>
        Path.IsPathFullyQualified(path) && Directory.Exists(Path.Combine(path, "steamapps"));

    public string prefix { get; init; } = "homeassistant";
    public int port { get; init; } = 1883;
    public bool tls { get; init; }
    public string Installation { get; init; } = Guid.NewGuid().ToString("N");
    public string DeviceId { get; init; } = "steam_" + Guid.NewGuid().ToString("N")[..12];
    public string Password()
    {
        return secret == "" ? "" : Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(secret), null, DataProtectionScope.CurrentUser));
    }

    public Settings WithPassword(string password) => this with
    {
        secret = password.Length == 0 ? "" : Convert.ToBase64String(ProtectedData.Protect(
            Encoding.UTF8.GetBytes(password), null, DataProtectionScope.CurrentUser))
    };

    public string? Validate()
    {
        if (host == null || user == null || secret == null || string.IsNullOrWhiteSpace(root) || string.IsNullOrEmpty(prefix))
            return "Complete the Steam and broker settings.";
        if (host != "" && Uri.CheckHostName(host) == UriHostNameType.Unknown)
            return "Enter a broker host or IP without a URL or port.";
        if (port < 1 || port > 65535)
            return "Use a port between 1 and 65535.";
        if (!Regex.IsMatch(prefix, @"^[a-zA-Z0-9_-]+(/[a-zA-Z0-9_-]+)*$"))
            return "Use letters, numbers, underscores, hyphens or slashes in the discovery prefix.";
        if (user == "" && secret != "")
            return "Enter a username for this password.";
        if (!Guid.TryParseExact(Installation, "N", out _) || !Regex.IsMatch(DeviceId ?? "", @"^steam_[a-z0-9_]+$"))
            return "The device identity is invalid.";
        return null;
    }

    public static Settings Load(string path) => Load(path, out _);
    static Settings Load(string path, out bool migrate)
    {
        using var json = JsonDocument.Parse(File.ReadAllText(path));
        var value = json.Deserialize<Settings>();
        migrate = value != null && (!json.RootElement.TryGetProperty(nameof(Installation), out _) || !json.RootElement.TryGetProperty(nameof(DeviceId), out _));
        // Preserve the published Home Assistant entity IDs for existing v8 installations.
        if (value != null && !json.RootElement.TryGetProperty(nameof(DeviceId), out _))
            value = value with { DeviceId = "steam_" + Regex.Replace(Environment.MachineName.ToLowerInvariant(), "[^a-z0-9_]", "_") };
        if (value != null && !json.RootElement.TryGetProperty(nameof(root), out _))
            value = value with { root = DetectSteam() };
        if (value == null || value.Validate() != null)
            throw new InvalidDataException();
        value.Password();
        return value;
    }

    static bool Invalid(Exception ex) => ex is JsonException or InvalidDataException or FormatException or CryptographicException;
    public static Settings Restore(string path, out string notice)
    {
        notice = "";
        if (!File.Exists(path)) return FirstRun();
        try
        {
            var loaded = Load(path, out bool migrate);
            if (migrate) loaded.Save(path);
            return loaded;
        }
        catch (Exception e) when (Invalid(e))
        {
            var backup = Load(path + ".bak");
            notice = "Recovered settings from backup. Verify the broker and reconnect.";
            // A previous connection might have been intentionally disconnected.
            return backup with { host = "" };
        }
    }

    public void Save(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path)) ?? throw new InvalidDataException());
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(this));
            Load(temp);
            if (File.Exists(path))
            {
                string backup = path + ".bak";
                try { Load(path); }
                catch (Exception e) when (Invalid(e)) { backup = path + ".damaged"; }
                File.Replace(temp, path, backup);
            }
            else
                File.Move(temp, path);
        }
        finally
        {
            if (File.Exists(temp))
                File.Delete(temp);
        }
    }
}


