using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Json;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MQTTnet;
using MQTTnet.Client;
using MQTTnet.Formatter;

namespace V380Cameras;

internal enum CloudDiagnosticsMode
{
    History,
    LiveWithSeparateId,
    LiveWithIssuedId
}

// Protocol references: HA-V380 account.py and esp32-cctv-bridge cctv-vps.
// Report only selected fields. Vendor responses can contain reusable secrets.
internal static class CloudDiagnostics
{
    private static readonly HttpClient Http = new(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false
    }) { Timeout = TimeSpan.FromSeconds(15), MaxResponseContentBufferSize = 1024 * 1024 };

    internal static async Task CheckAsync(string username, string password, int deviceId, CloudDiagnosticsMode mode,
        Action<string> log, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var aes = Aes.Create();
        aes.Key = "1234567890123456"u8.ToArray();
        var clear = Encoding.UTF8.GetBytes(password);
        string encoded;
        try { encoded = Convert.ToHexStringLower(aes.EncryptEcb(clear, PaddingMode.PKCS7)); }
        finally { CryptographicOperations.ZeroMemory(clear); }
        var ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var login = await ProbeAsync("Account login", "https://mapi.av380.net/user/login", new
        {
            username, password = encoded, phonetoken = "100", timestamp = ts,
            sign = Md5(FormattableString.Invariant($"password={encoded}&phonetoken=100&timestamp={ts}&username={username}hsshop2016"))
        }, log, ct);
        var data = Get(login, "data");
        var token = Scalar(data, "access_token");
        if (!long.TryParse(Scalar(data, "user_id"), NumberStyles.None, CultureInfo.InvariantCulture, out var uid)
            || uid <= 0 || string.IsNullOrEmpty(token))
        {
            log("No usable session. Check account credentials or try an email/password login in V380 Pro.");
            return;
        }

        ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var inventory = await ProbeAsync("Camera inventory", "https://mapi.av380.net/device/list", new
        {
            accesstoken = token, from_app = "V380Pro", get_sub_server = 10,
            language = "en", registrationid = "", timestamp = ts, type = "all", ver = 1008,
            sign = Md5(FormattableString.Invariant($"accesstoken={token}&from_app=V380Pro&get_sub_server=10&language=en&registrationid=&timestamp={ts}&type=all&ver=1008hsshop2016"))
        }, log, ct);
        DescribeInventory(inventory, deviceId, log);

        var now = DateTimeOffset.UtcNow;
        long start = now.AddDays(-7).ToUnixTimeMilliseconds();
        long end = now.ToUnixTimeMilliseconds();
        const int count = 20;
        var alarms = await ProbeAsync("Alarm history (last 7 days, up to 20)", "https://alarmlist.av380.net/api/v2/data/alarm/list", new
        {
            dev_id = deviceId, start_time = start, end_time = end, token, count, uid, alarm_type = 0,
            asc = 0, filter_tag = Array.Empty<string>(), filter_summary = "",
            sign = Md5(FormattableString.Invariant($"alarm_type=0&asc=0&count={count}&dev_id={deviceId}&end_time={end}&start_time={start}&token={token}&uid={uid}hsdata2021"))
        }, log, ct);
        var rows = Get(alarms, "value");
        if (rows.ValueKind == JsonValueKind.Array)
        {
            log($"Alarm history returned {rows.GetArrayLength()} records.");
            foreach (var alarm in rows.EnumerateArray().Take(count)) log("  " + DescribeEvent(alarm));
        }
        else if (alarms.ValueKind == JsonValueKind.Object)
            log("Alarm history did not return a record array. Live delivery is a separate check.");

        if (mode != CloudDiagnosticsMode.History)
            await WatchAsync(uid, token, deviceId, mode == CloudDiagnosticsMode.LiveWithIssuedId, log, ct);
    }

    private static void DescribeInventory(JsonElement inventory, int deviceId, Action<string> log)
    {
        foreach (var key in new[] { "data", "data_share" })
        {
            var section = Get(inventory, key);
            string label = key == "data" ? "Owned cameras" : "Shared cameras";
            if (section.ValueKind != JsonValueKind.Array) { log(label + " section unavailable."); continue; }
            log($"{label}: {section.GetArrayLength()}");
            foreach (var row in section.EnumerateArray())
            {
                if (Scalar(row, "device_id", "dev_id") != deviceId.ToString(CultureInfo.InvariantCulture)) continue;
                log(label + " includes the selected camera.");
                var fields = new[] { "type", "platform", "pver", "ability", "version", "fw_version", "hw_version", "sw_version" };
                foreach (string field in fields)
                {
                    var value = Scalar(row, field);
                    // Only simple version/capability values. Never print names, IDs or arbitrary data.
                    if (value.Length is > 0 and <= 48 && value.All(c => char.IsAsciiDigit(c) || c is '.' or '-'))
                        log($"  {field}={value}");
                    else if (Get(row, field).ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
                        log($"  {field} present ({Get(row, field).ValueKind})");
                }
            }
        }
    }

    private static async Task WatchAsync(long uid, string token, int deviceId, bool useIssuedId, Action<string> log, CancellationToken ct)
    {
        var clientInfo = new { AV = "2.2.90", SV = "13", BR = "samsung", LN = "en", sys = 1, brand = 0, appid = 2 };
        var body = JsonSerializer.Serialize(new { UID = uid, atoken = token, pver = 3, client = clientInfo });
        long time = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var sig = Md5(Md5(body + "oplatformV1") + time.ToString(CultureInfo.InvariantCulture));
        var center = await ProbeAsync("Message center", FormattableString.Invariant(
            $"https://msglogin.av380.net:8443/v1/app/login?signature={sig}&timestamp={time}"), body, log, ct);
        var data = Get(center, "data");
        if (Scalar(center, "code") != "5600") return;
        if (!Uri.TryCreate(Scalar(data, "url"), UriKind.Absolute, out var broker)
            || broker.Scheme != "mqtts" || string.IsNullOrEmpty(broker.Host)
            || !string.IsNullOrEmpty(broker.UserInfo))
        {
            log("MQTT stopped. Message center did not supply a TLS broker.");
            return;
        }
        var user = Scalar(data, "user");
        var pass = Scalar(data, "pass");
        var clientId = Scalar(data, "cid");
        if (user.Length == 0 || pass.Length == 0 || clientId.Length == 0)
        {
            log("Message center did not supply complete broker credentials.");
            return;
        }

        int port = broker.Port > 0 ? broker.Port : 4883;
        log($"MQTT broker: {broker.HostNameType} · TLS on port {port}. Credential expiry field "
            + (Get(data, "expired").ValueKind is JsonValueKind.Undefined or JsonValueKind.Null ? "absent." : "present."));
        if (!await CheckBrokerTransportAsync(broker.IdnHost, port, log, ct))
        {
            log("MQTT login skipped because the broker transport check failed.");
            return;
        }

        var factory = new MqttFactory();
        using var mqtt = factory.CreateMqttClient();
        // Only use the exact ID in the test the user selected explicitly.
        log(useIssuedId ? "MQTT client ID · server-issued" : "MQTT client ID · separate diagnostic suffix");
        var options = new MqttClientOptionsBuilder()
            .WithProtocolVersion(MqttProtocolVersion.V500)
            .WithTcpServer(broker.IdnHost, port)
            .WithoutThrowOnNonSuccessfulConnectResponse()
            .WithTlsOptions(tls => tls.UseTls())
            .WithKeepAlivePeriod(TimeSpan.FromMinutes(1))
            .WithCredentials(user, pass)
            .WithClientId(useIssuedId ? clientId : clientId + "_diag_" + Guid.NewGuid().ToString("N")[..8])
            .Build();
        string topic = FormattableString.Invariant($"UID/{uid}/message");
        int received = 0;
        int cameraMatches = 0;
        string selectedId = deviceId.ToString(CultureInfo.InvariantCulture);
        string Counts() => $"{Volatile.Read(ref received)} new messages · {Volatile.Read(ref cameraMatches)} matched selected camera";
        var disconnected = new TaskCompletionSource<MqttClientDisconnectedEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
        mqtt.DisconnectedAsync += args =>
        {
            disconnected.TrySetResult(args);
            return Task.CompletedTask;
        };
        mqtt.ApplicationMessageReceivedAsync += message =>
        {
            var packet = message.ApplicationMessage;
            if (packet.Topic != topic || packet.Retain) return Task.CompletedTask;
            int ordinal = Interlocked.Increment(ref received);
            if (packet.PayloadSegment.Count is > 0 and <= 65536)
            {
                try
                {
                    using var doc = JsonDocument.Parse(packet.PayloadSegment.AsMemory());
                    var ev = doc.RootElement;
                    var nested = Get(ev, "data");
                    if (nested.ValueKind == JsonValueKind.Object) ev = nested;
                    var device = Scalar(ev, "dev_id", "device_id", "devId", "deviceId", "did");
                    bool selected = device == selectedId;
                    if (selected) Interlocked.Increment(ref cameraMatches);
                    log($"MQTT message {ordinal} · {(device.Length == 0 ? "camera unknown" : selected ? "selected camera" : "another camera")} · {DescribeEvent(ev)}");
                }
                catch (JsonException)
                {
                    log($"MQTT message {ordinal} · non-JSON · {packet.PayloadSegment.Count} bytes");
                }
            }
            else log($"MQTT message {ordinal} · {packet.PayloadSegment.Count} bytes");
            return Task.CompletedTask;
        };
        string stage = "MQTT login";
        var timer = Stopwatch.StartNew();
        try
        {
            log(stage + "…");
            using var setup = CancellationTokenSource.CreateLinkedTokenSource(ct);
            setup.CancelAfter(TimeSpan.FromSeconds(15));
            var connect = await mqtt.ConnectAsync(options, setup.Token);
            log($"MQTT CONNACK · {connect.ResultCode} ({(int)connect.ResultCode}) · {timer.ElapsedMilliseconds} ms");
            if (connect.ResultCode != MqttClientConnectResultCode.Success)
            {
                if (!useIssuedId && connect.ResultCode is MqttClientConnectResultCode.NotAuthorized
                    or MqttClientConnectResultCode.ClientIdentifierNotValid)
                    log("For comparison, close V380 Pro and choose Live test with issued ID.");
                return;
            }
            stage = "MQTT subscribe";
            timer.Restart();
            var subscription = factory.CreateSubscribeOptionsBuilder().WithTopicFilter(topic,
                MQTTnet.Protocol.MqttQualityOfServiceLevel.AtLeastOnce).Build();
            var reply = await mqtt.SubscribeAsync(subscription, setup.Token);
            log("MQTT SUBACK · " + string.Join(", ", reply.Items.Select(item => item.ResultCode))
                + $" · {timer.ElapsedMilliseconds} ms");
            if (!reply.Items.Any(item => (int)item.ResultCode < 128)) return;
            stage = "MQTT listener";
            timer.Restart();
            await MonitorBrokerAsync(mqtt, disconnected.Task, Counts, log, TimeSpan.FromSeconds(30), ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            log($"{stage} failed · {Failure(ex)} · {timer.ElapsedMilliseconds} ms");
        }
    }

    internal static async Task MonitorBrokerAsync(IMqttClient mqtt, Task<MqttClientDisconnectedEventArgs> disconnected,
        Func<string> counts, Action<string> log, TimeSpan pingInterval, CancellationToken ct)
    {
        log($"MQTT listening until stopped · broker check every {pingInterval.TotalSeconds:0} s");
        try
        {
            while (true)
            {
                try
                {
                    var result = await disconnected.WaitAsync(pingInterval, ct);
                    log($"MQTT disconnected · {result.Reason}"
                        + (result.Exception == null ? "" : $" · {Failure(result.Exception)}"));
                    break;
                }
                catch (TimeoutException)
                {
                    // A live socket flag cannot confirm the broker is still responding.
                }

                using var pingTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                pingTimeout.CancelAfter(TimeSpan.FromSeconds(10));
                var ping = Stopwatch.StartNew();
                try
                {
                    await mqtt.PingAsync(pingTimeout.Token);
                    log($"MQTT connected · PINGRESP in {ping.ElapsedMilliseconds} ms · {counts()}");
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    log($"MQTT broker check failed · {Failure(ex)}");
                    break;
                }
            }
        }
        finally
        {
            log($"MQTT finished · {counts()}");
        }
    }

    // Check the broker before handing it any account-derived MQTT credentials.
    internal static async Task<bool> CheckBrokerTransportAsync(string host, int port, Action<string> log, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(12));
        string stage = "Broker DNS";
        var timer = Stopwatch.StartNew();
        try
        {
            var addresses = await System.Net.Dns.GetHostAddressesAsync(host, deadline.Token);
            if (addresses.Length == 0)
            {
                log("Broker DNS returned no addresses.");
                return false;
            }
            log($"Broker DNS · {addresses.Length} address(es) · {timer.ElapsedMilliseconds} ms");

            stage = "Broker TCP";
            timer.Restart();
            using var socket = new TcpClient();
            await socket.ConnectAsync(addresses, port, deadline.Token);
            log($"Broker TCP connected · {timer.ElapsedMilliseconds} ms");

            stage = "Broker TLS";
            timer.Restart();
            using var tls = new SslStream(socket.GetStream(), false, (_, certificate, chain, errors) =>
            {
                log($"Broker certificate · {errors}");
                if (chain != null)
                {
                    var flags = chain.ChainStatus.Select(status => status.Status).Distinct().ToArray();
                    if (flags.Length > 0) log("  Certificate chain · " + string.Join(", ", flags));
                }
                if (certificate is X509Certificate2 leaf)
                    log($"  Leaf certificate · expires {leaf.NotAfter.ToUniversalTime():yyyy-MM-dd} UTC");
                return errors == SslPolicyErrors.None;
            });
            await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = host }, deadline.Token);
            log($"Broker TLS verified · {tls.SslProtocol} · {timer.ElapsedMilliseconds} ms");
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            log($"{stage} failed · {Failure(ex)} · {timer.ElapsedMilliseconds} ms");
            return false;
        }
    }

    private static async Task<JsonElement> ProbeAsync(string name, string url, object payload, Action<string> log, CancellationToken ct)
    {
        log(name + "…");
        var time = Stopwatch.StartNew();
        try
        {
            using var content = payload is string raw
                ? (HttpContent)new StringContent(raw, Encoding.UTF8, "application/json")
                : JsonContent.Create(payload);
            using var response = await Http.PostAsync(url, content, ct);
            log($"  HTTP {(int)response.StatusCode} · {time.ElapsedMilliseconds} ms");
            if (!response.IsSuccessStatusCode) return default;
            var bytes = await response.Content.ReadAsByteArrayAsync(ct);
            using var doc = JsonDocument.Parse(bytes);
            var root = doc.RootElement;
            var resultCodes = new[] { "result", "error_code", "code", "desc" }
                .Select(key => (key, value: Scalar(root, key)))
                .Where(code => int.TryParse(code.value, NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
                .Select(code => code.key + "=" + code.value);
            log($"  {bytes.Length} bytes · {root.ValueKind} · {string.Join(" · ", resultCodes)}");
            return root.Clone();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            log($"  Failed · {Failure(ex)} · {time.ElapsedMilliseconds} ms");
            return default;
        }
    }

    private static string Failure(Exception ex)
    {
        var types = new List<string>();
        for (Exception? error = ex; error != null && types.Count < 4; error = error.InnerException)
            types.Add(error switch
            {
                HttpRequestException http => http.HttpRequestError.ToString(),
                SocketException socket => $"{nameof(SocketException)} ({socket.SocketErrorCode})",
                OperationCanceledException => "Timed out",
                _ => error.GetType().Name
            });
        return string.Join(" → ", types);
    }

    internal static string DescribeEvent(JsonElement ev)
    {
        var info = new List<string>();
        foreach (var key in new[] { "alarm_type", "alarmType", "alarm_level", "event_type", "eventType", "type", "event", "ctype" })
        {
            string value = Scalar(ev, key);
            if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var code))
                info.Add($"{key}={code}");
        }
        foreach (var key in new[] { "alarm_time", "alarmTime", "time", "timestamp", "create_time", "time_ms" })
        {
            string value = Scalar(ev, key);
            if (!long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out long epoch)) continue;
            if (epoch is >= 1_000_000_000_000 and <= 4_102_444_800_000) epoch /= 1000;
            if (epoch is >= 1_000_000_000 and <= 4_102_444_800)
                info.Add($"{key}={DateTimeOffset.FromUnixTimeSeconds(epoch):u}");
        }
        if (ev.ValueKind == JsonValueKind.Object)
        {
            info.Add($"{ev.EnumerateObject().Count()} fields");
            if (new[] { "image", "image_url", "pic", "pic_url", "url", "snapshot" }.Any(k => Get(ev, k).ValueKind == JsonValueKind.String))
                info.Add("media reference present");
        }
        return info.Count == 0 ? ev.ValueKind.ToString() : string.Join(" · ", info);
    }

    private static JsonElement Get(JsonElement obj, string key) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(key, out var value) ? value : default;

    private static string Scalar(JsonElement obj, params string[] keys)
    {
        foreach (var key in keys)
        {
            var value = Get(obj, key);
            if (value.ValueKind is JsonValueKind.String or JsonValueKind.Number) return value.ToString();
        }
        return "";
    }

    private static string Md5(string value) => Convert.ToHexStringLower(MD5.HashData(Encoding.UTF8.GetBytes(value)));
}
