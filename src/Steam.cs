using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Globalization;
using System.Collections.Generic;
using System.Text.Json.Serialization;

// Order defines which game Home Assistant presents first.
enum Phase
{
    Downloading,
    Starting,
    Installing,
    Queued,
    Paused,
    Scheduled,
    Required
}

[Flags]
enum State
{
    Required = 2,
    Queued = 16,
    Running = 256,
    Paused = 512,
    Started = 1024,
    Removing = 2048,
    Downloading = 1048576
}

sealed record Game(long appid, string name, [property: JsonIgnore] Phase Phase, long total, long downloaded, bool estimated = false, bool stale = false)
{
    public string status => stale ? "Stale" : Phase == Phase.Required ? "Update required" : Phase.ToString();
    public double progress => total <= 0 ? 0 : Math.Round(Math.Min(estimated ? 99.9 : 100, 100.0 * downloaded / total), 1);
}

// Keep the transfer identity while Steam alternates network and disk work.
sealed class Transfer
{
    static readonly Regex Events = new(@"^\[([0-9 :\-]+)\] (?:AppID (\d+) (update started : download (\d+)/(\d+)|update canceled|scheduler finished|state changed : .*|App update changed : .*)|Current download rate: ([\d.]+) Mbps)", RegexOptions.Multiline | RegexOptions.Compiled);
    const int BytesPerMegabyte = 1_000_000;
    const int MaxRead = 4 * 1024 * 1024;
    readonly Queue<double> history = new();
    long offset, id, total, highWater;
    byte[] tail = Array.Empty<byte>();
    DateTime last, created;
    double bytes, rate;
    Phase phase;
    public double Speed { get; private set; }
    public double[] History => Speed > 0 ? history.ToArray() : Array.Empty<double>();

    public void Reset()
    {
        Speed = 0;
        id = offset = 0;
        history.Clear();
        tail = Array.Empty<byte>();
        rate = 0;
    }

    public void Read(string file)
    {
        Speed = 0;
        if (!File.Exists(file))
        {
            Reset();
            return;
        }

        using var f = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var stamp = File.GetCreationTimeUtc(file);
        long end = f.Length;
        // Check a short overlap to detect truncation followed by rapid regrowth.
        if (stamp != created || end < offset || end - offset > MaxRead)
            Reset();
        created = stamp;
        if (offset > 0)
        {
            f.Position = offset - tail.Length;
            byte[] check = new byte[tail.Length];
            f.ReadExactly(check);
            if (!check.SequenceEqual(tail))
                Reset();
        }

        long start = offset == 0 ? Math.Max(0, end - MaxRead) : offset;
        if (start == end)
            return;
        f.Position = start;
        var data = new byte[end - start];
        f.ReadExactly(data);
        int complete = Array.LastIndexOf(data, (byte)10) + 1;
        if (complete == 0)
            return;
        Parse(Encoding.UTF8.GetString(data, 0, complete));
        offset = start + complete;
        tail = data[Math.Max(0, complete - 96)..complete];
    }

    void Parse(string text)
    {
        foreach (Match m in Events.Matches(text))
        {
            var g = m.Groups;
            if (!DateTime.TryParseExact(g[1].Value, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var t))
                continue;
            if (g[6].Success)
            {
                if (id == 0 || phase is Phase.Installing or Phase.Paused || !double.TryParse(g[6].Value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var sample) || !double.IsFinite(sample))
                    continue;
                rate = sample / 8; // Steam logs Mbps. All rates downstream are decimal MB/s.
                history.Enqueue(rate);
                if (history.Count > 30)
                    history.Dequeue();
                // Steam normally samples once per minute. Do not extrapolate through long gaps.
                bytes += Math.Clamp((t - last).TotalSeconds, 0, 90) * rate * BytesPerMegabyte;
                last = t;
                phase = rate > 0 ? Phase.Downloading : Phase.Starting;
                continue;
            }

            if (!long.TryParse(g[2].Value, out long app))
                continue;
            string s = g[3].Value;
            if (g[5].Success)
            {
                id = 0;
                rate = 0;
                history.Clear();
                if (!long.TryParse(g[5].Value, out total) || total <= 0 || !long.TryParse(g[4].Value, out var done))
                    continue;
                id = app;
                highWater = done;
                bytes = done;
                last = t;
                phase = Phase.Starting;
            }
            else if (app == id)
            {
                if (s.Contains("Update Paused"))
                {
                    Accumulate(t);
                    phase = Phase.Paused;
                    rate = 0;
                    last = t;
                }
                else if (s.StartsWith("update canceled") || s.StartsWith("scheduler finished") || (s.StartsWith("state changed") && !s.Contains("Update Running")))
                {
                    id = 0;
                    rate = 0;
                }
                else if (s.StartsWith("App update"))
                {
                    if (!s.Contains("Downloading"))
                    {
                        Accumulate(t);
                        phase = Phase.Installing;
                        rate = 0;
                        last = t;
                    }
                    else if (phase is Phase.Installing or Phase.Paused)
                    {
                        phase = Phase.Starting;
                        last = t;
                    }
                }
            }
        }
    }

    // Steam pauses rate samples during disk work. Bank only the interval since the last sample.
    void Accumulate(DateTime time) => bytes += Math.Clamp((time - last).TotalSeconds, 0, 65) * rate * BytesPerMegabyte;

    public Game Apply(Game game)
    {
        double age = (DateTime.Now - last).TotalSeconds;
        if (game.stale || game.appid != id || age < 0 || (age >= 130 && phase != Phase.Installing && phase != Phase.Paused) || (game.total > 0 && game.total != total))
            return game;
        if (game.Phase == Phase.Paused && phase != Phase.Paused) return game;
        Speed = rate;
        long estimate = (long)Math.Min(total * .999, bytes + Math.Min(age, 65) * rate * BytesPerMegabyte);
        highWater = Math.Max(highWater, estimate);
        return game with
        {
            Phase = phase,
            total = total,
            downloaded = Math.Max(game.downloaded, highWater),
            estimated = highWater > game.downloaded
        };
    }
}

sealed class Steam
{
    HashSet<string>? knownLibraries;
    static readonly Regex Pair = new("\"([^\"]+)\"\\s+\"((?:\\\\.|[^\"\\\\])*)\"", RegexOptions.Compiled);
    readonly Dictionary<string, (long Length, DateTime Changed, Game? Game)> cache = new(StringComparer.OrdinalIgnoreCase);
    readonly Transfer transfer = new();
    public double rate => transfer.Speed;
    public double[] samples => transfer.History;
    public int libraries { get; private set; }
    public string Warning { get; private set; } = "";

    static string Read(string path)
    {
        using var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (f.Length > 2000000)
            throw new InvalidDataException();
        using var reader = new StreamReader(f);
        return reader.ReadToEnd();
    }

    static Game? Manifest(string text)
    {
        if (!text.TrimEnd().EndsWith("}"))
            throw new InvalidDataException();
        var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match m in Pair.Matches(text))
            fields.TryAdd(m.Groups[1].Value, m.Groups[2].Value.Replace("\\\"", "\""));
        long Number(string key)
        {
            if (!fields.TryGetValue(key, out var value))
                return 0;
            if (!long.TryParse(value, out var n) || n < 0)
                throw new InvalidDataException();
            return n;
        }

        long id = Number("appid");
        State flags = (State)Number("StateFlags");
        if (id == 0 || flags == 0)
            throw new InvalidDataException();
        const State Pending = State.Queued | State.Running | State.Started | State.Downloading;
        if ((flags & (Pending | State.Required | State.Paused)) == 0 || flags.HasFlag(State.Removing))
            return null;
        var phase = flags.HasFlag(State.Paused) ? Phase.Paused : Number("ScheduledAutoUpdate") > 0 ? Phase.Scheduled : (flags & Pending) != 0 ? Phase.Queued : Phase.Required;
        return new Game(id, fields.GetValueOrDefault("name", id.ToString()), phase, Number("BytesToDownload"), Number("BytesDownloaded"));
    }

    public static bool ReadError(Exception e) => e is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException;
    public List<Game> Scan(string root)
    {
        string main = Path.Combine(root, "steamapps");
        if (!Settings.IsSteamFolder(root))
            throw new DirectoryNotFoundException();
        var issues = new List<string>();
        var folders = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { main };
        string index = Path.Combine(main, "libraryfolders.vdf");
        try
        {
            string text = Read(index);
            if (!text.TrimEnd().EndsWith("}") || !text.Contains("\"path\"", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException();
            foreach (Match m in Pair.Matches(text))
            {
                if (!m.Groups[1].Value.Equals("path", StringComparison.OrdinalIgnoreCase)) continue;
                string path = m.Groups[2].Value.Replace(@"\\", @"\");
                if (!Path.IsPathFullyQualified(path)) throw new InvalidDataException();
                folders.Add(Path.Combine(path, "steamapps"));
            }
            knownLibraries = folders;
        }
        catch (Exception e) when (ReadError(e))
        {
            if (knownLibraries == null) throw;
            folders = knownLibraries;
            issues.Add("libraryfolders.vdf");
        }

        try
        {
            transfer.Read(Path.Combine(root, "logs", "content_log.txt"));
        }
        catch (Exception e) when (ReadError(e))
        {
            issues.Add("content_log.txt");
            transfer.Reset();
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var games = new Dictionary<long, Game>();
        libraries = 0;
        foreach (string dir in folders)
        {
            string[] files;
            try
            {
                files = Directory.GetFiles(dir, "appmanifest_*.acf");
                libraries++;
            }
            catch (Exception e) when (ReadError(e) && dir != main)
            {
                issues.Add(dir);
                foreach (var item in cache.Where(p => Path.GetDirectoryName(p.Key) == dir))
                {
                    seen.Add(item.Key);
                    if (item.Value.Game is Game old)
                        games[old.appid] = old with
                        {
                            stale = true
                        };
                }

                continue;
            }

            foreach (string file in files)
            {
                seen.Add(file);
                cache.TryGetValue(file, out var old);
                try
                {
                    var info = new FileInfo(file);
                    long length = info.Length;
                    var stamp = info.LastWriteTimeUtc;
                    if (old.Length != length || old.Changed != stamp)
                    {
                        var parsed = Manifest(Read(file));
                        info.Refresh();
                        if (info.Length != length || info.LastWriteTimeUtc != stamp)
                            throw new IOException();
                        cache[file] = old = (length, stamp, parsed);
                    }

                    if (old.Game != null)
                        games[old.Game.appid] = transfer.Apply(old.Game);
                }
                catch (Exception e) when (ReadError(e))
                {
                    issues.Add(Path.GetFileName(file));
                    if (old.Game != null)
                        games[old.Game.appid] = old.Game with
                        {
                            stale = true
                        };
                }
            }
        }

        foreach (var file in cache.Keys.Where(k => !seen.Contains(k)).ToArray())
            cache.Remove(file);
        Warning = issues.Count == 0 ? "" : $"Steam data may be out of date. Check {issues[0]}" + (issues.Count > 1 ? $" and {issues.Count - 1} other files." : ".");
        return games.Values.OrderBy(g => g.stale).ThenBy(g => g.Phase).ThenBy(g => g.name).ToList();
    }
}

