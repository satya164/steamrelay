using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Threading.Channels;
using System.Net;
using System.Net.Sockets;
using MQTTnet;
using MQTTnet.Protocol;
using Xunit;

public sealed class MosquittoTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BrokerLifecycle(bool anonymous)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var token = deadline.Token;
        int port;
        using (var listener = new TcpListener(IPAddress.Loopback, 0))
        {
            listener.Start();
            port = ((IPEndPoint)listener.LocalEndpoint).Port;
        }
        var config = Path.GetTempFileName();
        File.WriteAllText(config, $"listener {port} 127.0.0.1\nallow_anonymous {anonymous.ToString().ToLowerInvariant()}\npersistence false\n");
        var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("MOSQUITTO_EXE") ?? "mosquitto")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            ArgumentList = { "-c", config }
        };
        using var server = Process.Start(start) ?? throw new InvalidOperationException();
        try
        {
            while (true)
            {
                if (server.HasExited) throw new IOException("Mosquitto stopped at startup.");
                using var probe = new TcpClient();
                try { await probe.ConnectAsync("127.0.0.1", port, token); break; }
                catch (SocketException) { await Task.Delay(60, token); }
            }
            var settings = new Settings { host = "127.0.0.1", port = port };
            var ha = new HomeAssistant(settings);
            var events = Channel.CreateUnbounded<(string topic, string payload)>();
            var statuses = Channel.CreateUnbounded<(string state, string detail)>();
            using var observer = new MqttClientFactory().CreateMqttClient();
            if (anonymous)
            {
                await observer.ConnectAsync(new MqttClientOptionsBuilder().WithTcpServer(settings.host, port).Build(), token);
                observer.ApplicationMessageReceivedAsync += e =>
                {
                    events.Writer.TryWrite((e.ApplicationMessage.Topic, e.ApplicationMessage.ConvertPayloadToString()));
                    return Task.CompletedTask;
                };
                await observer.SubscribeAsync("#", MqttQualityOfServiceLevel.AtLeastOnce, token);
            }
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
            var broker = new Broker(settings, (state, detail) => statuses.Writer.TryWrite((state, detail)));
            broker.Update(RelayTests.Data(500));
            var running = broker.RunAsync(stop.Token);
            async Task<string> Next(string topic)
            {
                while (true)
                {
                    var evt = await events.Reader.ReadAsync(token);
                    if (evt.topic == topic) return evt.payload;
                }
            }
            try
            {
                var status = await statuses.Reader.ReadAsync(token);
                if (!anonymous)
                {
                    Assert.Equal("Retrying", status.state);
                    Assert.Contains("permissions", status.detail);
                    return;
                }
                Assert.Equal("Connected", status.state);
                Assert.Equal("online", await Next(ha.Topic + "/availability"));
                await observer.PublishAsync(new MqttApplicationMessageBuilder().WithTopic("homeassistant/status").WithPayload("online").Build(), token);
                foreach (var m in ha.Discovery()) Assert.Equal(m.Payload, await Next(m.Topic));
                Assert.Contains("Sample", await Next(ha.Topic + "/queue"));
                Assert.Contains("\"progress\":50", await Next(ha.Topic + "/state"));
                Assert.Equal("online", await Next(ha.Topic + "/availability"));
            }
            finally
            {
                await stop.CancelAsync();
                try { await running.WaitAsync(token); } catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
            }
            Assert.Equal("offline", await Next(ha.Topic + "/availability"));
        }
        finally
        {
            if (!server.HasExited) server.Kill();
            await server.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(4));
            File.Delete(config);
        }
    }
}
