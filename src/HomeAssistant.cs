using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

sealed record Sensor(string Key, string Name, string Icon, string? Unit = null);
sealed class HomeAssistant(Settings settings)
{
    internal static readonly Sensor[] Sensors = [
        new("count","Downloads","format-list-bulleted"),
        new("current","Current game","gamepad-variant"),
        new("progress","Progress","progress-download","%"),
        new("status","Status","download"),
        new("speed","Speed","speedometer","Mbit/s"),
        new("estimated","Progress source","information-outline")
    ];
    public string Topic => "steamrelay/" + settings.DeviceId;
    public IEnumerable<(string Topic, string Payload)> Discovery()
    {
        foreach (var sensor in Sensors)
        {
            var id = settings.DeviceId;
            var config = new Dictionary<string, object>
            {
                ["name"] = sensor.Name,
                ["unique_id"] = id + "_" + sensor.Key,
                ["icon"] = "mdi:" + sensor.Icon,
                ["state_topic"] = Topic + "/state",
                ["availability_topic"] = Topic + "/availability",
                ["value_template"] = "{{ value_json." + sensor.Key + " }}",
                ["device"] = new
                {
                    identifiers = new[] { id },
                    name = "Steam " + Environment.MachineName,
                    manufacturer = "Steam Relay",
                    model = "Windows download monitor"
                }
            };
            if (sensor.Unit != null) config["unit_of_measurement"] = sensor.Unit;
            if (sensor.Key == "count") config["json_attributes_topic"] = Topic + "/queue";
            yield return ($"{settings.prefix}/sensor/{id}/{sensor.Key}/config", JsonSerializer.Serialize(config));
        }
    }

    string? oldQueue, oldState, signature, availability;
    long sent;
    // Home Assistant forces an attribute update on every queue message. Keep the existing
    // downloads array and refresh its byte counters at most once per minute between changes.
    public IEnumerable<(string Topic, string Payload)> Changes(Snapshot? data, bool force, long now)
    {
        if (data != null)
        {
            var games = data.Games;
            var first = games.FirstOrDefault();
            var key = JsonSerializer.Serialize(games.Select(g => new { g.appid, g.name, g.status, g.total, g.estimated }));
            if (force || signature != key || now - sent >= 60000)
            {
                var queue = JsonSerializer.Serialize(new { downloads = games });
                if (force || queue != oldQueue) yield return (Topic + "/queue", queue);
                signature = key; oldQueue = queue; sent = now;
            }
            var state = JsonSerializer.Serialize(new
            {
                count = games.Count,
                current = first?.name ?? "None",
                progress = first?.progress ?? 0,
                status = first?.status ?? "Idle",
                speed = data.Rate,
                estimated = first == null ? "Idle" : first.stale ? "Stale" : first.estimated ? "Estimated" : first.total == 0 ? "Unknown" : "Steam checkpoint"
            });
            if (force || state != oldState) yield return (Topic + "/state", state);
            oldState = state;
        }
        var active = data == null ? "offline" : "online";
        if (force || availability != active) yield return (Topic + "/availability", active);
        availability = active;
    }
}
