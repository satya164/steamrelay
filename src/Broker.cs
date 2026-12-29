using System;
using System.Threading;
using System.Threading.Tasks;
using System.Threading.Channels;
using System.Security.Authentication;
using MQTTnet;

using MQTTnet.Formatter;
using MQTTnet.Protocol;

sealed class Broker(Settings settings, Action<string, string> status)
{
    const MqttQualityOfServiceLevel Qos = MqttQualityOfServiceLevel.AtLeastOnce;
    readonly Channel<bool> wake = Channel.CreateBounded<bool>(1);
    volatile Snapshot? latest;
    int refresh;
    public void Update(Snapshot? value)
    {
        latest = value;
        wake.Writer.TryWrite(true);
    }
    static string Explain(Exception ex)
    {
        if (ex is UnauthorizedAccessException)
            return "Check your MQTT username, password and broker permissions.";
        if (ex.GetBaseException() is AuthenticationException)
            return "Check the TLS certificate, broker name and port.";
        if (ex is TimeoutException or OperationCanceledException)
            return "The broker timed out. Check its address and port.";
        return "Cannot communicate with the broker. Check the host, port, TLS and MQTT permissions.";
    }
    public async Task RunAsync(CancellationToken token)
    {
        int retries = 0;
        while (!token.IsCancellationRequested)
        {
            try
            {
                await ConnectedAsync(() => retries = 0, token);
            }
            catch (Exception e) when (!token.IsCancellationRequested)
            {
                Diagnostics.Log.Record("MQTT", e);
                int seconds = Math.Min(60, 5 << Math.Min(retries++, 4));
                status("Retrying", $"{Explain(e)} Retrying in {seconds} seconds.");
                await Task.Delay(TimeSpan.FromSeconds(seconds), token);
            }
            catch (Exception) when (token.IsCancellationRequested) { return; }
        }
    }
    async Task ConnectedAsync(Action ready, CancellationToken token)
    {
        using var client = new MqttClientFactory().CreateMqttClient();
        var ha = new HomeAssistant(settings);
        var options = new MqttClientOptionsBuilder().WithTcpServer(settings.host, settings.port)
            .WithProtocolVersion(MqttProtocolVersion.V311).WithClientId("sr" + settings.Installation[..20])
            .WithTimeout(TimeSpan.FromSeconds(8)).WithKeepAlivePeriod(TimeSpan.FromSeconds(30))
            .WithWillTopic(ha.Topic + "/availability").WithWillPayload("offline").WithWillRetain()
            .WithWillQualityOfServiceLevel(Qos);
        if (settings.user != "") options.WithCredentials(settings.user, settings.Password());
        if (settings.tls) options.WithTlsOptions(t => t.UseTls().WithTargetHost(settings.host));
        client.DisconnectedAsync += _ => { wake.Writer.TryWrite(true); return Task.CompletedTask; };
        client.ApplicationMessageReceivedAsync += e =>
        {
            if (e.ApplicationMessage.ConvertPayloadToString() == "online")
            {
                Interlocked.Exchange(ref refresh, 1);
                wake.Writer.TryWrite(true);
            }
            return Task.CompletedTask;
        };
        async Task Publish(string topic, string payload, CancellationToken ct)
        {
            var msg = new MqttApplicationMessageBuilder().WithTopic(topic).WithPayload(payload)
                .WithQualityOfServiceLevel(Qos).WithRetainFlag().Build();
            var result = await client.PublishAsync(msg, ct).WaitAsync(TimeSpan.FromSeconds(8), ct);
            if (!result.IsSuccess) throw new InvalidOperationException();
        }
        try
        {
            var result = await client.ConnectAsync(options.Build(), token).WaitAsync(TimeSpan.FromSeconds(12), token);
            if (result.ResultCode is MqttClientConnectResultCode.BadUserNameOrPassword or MqttClientConnectResultCode.NotAuthorized) throw new UnauthorizedAccessException();
            if (result.ResultCode != MqttClientConnectResultCode.Success) throw new InvalidOperationException();
            var sub = await client.SubscribeAsync(settings.prefix + "/status", Qos, token).WaitAsync(TimeSpan.FromSeconds(8), token);
            bool subscribed = System.Linq.Enumerable.All(sub.Items, i => (int)i.ResultCode < 128);
            Interlocked.Exchange(ref refresh, 1);
            do
            {
                token.ThrowIfCancellationRequested();
                if (!client.IsConnected) throw new InvalidOperationException();
                bool force = Interlocked.Exchange(ref refresh, 0) == 1;
                if (force) foreach (var m in ha.Discovery()) await Publish(m.Topic, m.Payload, token);
                foreach (var m in ha.Changes(latest, force, Environment.TickCount64)) await Publish(m.Topic, m.Payload, token);
                ready();
                status("Connected", subscribed ? "Topic prefix  ·  " + ha.Topic : "Discovery retained. Allow reading the Home Assistant status topic to refresh on restart.");
                await wake.Reader.ReadAsync(token);
            } while (true);
        }
        finally
        {
            if (token.IsCancellationRequested && client.IsConnected)
            {
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                try
                {
                    await Publish(ha.Topic + "/availability", "offline", deadline.Token);
                    await client.DisconnectAsync(new MqttClientDisconnectOptions(), deadline.Token);
                }
                catch (Exception)
                {
                    // Disposal closes the transport. The retained will covers an unacknowledged shutdown.
                }
            }
        }
    }
}


