using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace VRLinkPro
{
    public sealed class AlvrTelemetrySnapshot
    {
        public bool Connected { get; init; }
        public DateTime LastUpdateUtc { get; init; }
        public bool HasStats { get; init; }
        public double TotalLatencyMs { get; init; }
        public double EncoderMs { get; init; }
        public double NetworkMs { get; init; }
        public double DecoderMs { get; init; }
        public double DecoderQueueMs { get; init; }
        public double ClientFps { get; init; }
        public double ServerFps { get; init; }
        public double BitrateMbps { get; init; }
        public long PacketsLostPerSec { get; init; }
        public long PacketsLostTotal { get; init; }
        public int BatteryHmd { get; init; } = -1;
        public bool HmdPlugged { get; init; }
        public int AutoIdrCount { get; init; }
        public DateTime? LastIdrUtc { get; init; }
    }

    /// <summary>
    /// Direct closed-loop telemetry and control client for driver_alvr_server.dll on 127.0.0.1:8082.
    /// Listens to ws://127.0.0.1:8082/api/events and sends InsertIdr / dashboard requests with X-ALVR header.
    /// </summary>
    public sealed class AlvrTelemetryClient : IDisposable
    {
        private readonly string _wsUri;
        private readonly string _dashboardRequestUri;
        private readonly HttpClient _http;
        private readonly object _lock = new();
        private CancellationTokenSource _cts;
        private Task _loopTask;

        private bool _connected;
        private bool _hasStats;
        private DateTime _lastUpdateUtc;
        private DateTime _lastGraphStatsUtc;
        private double _totalLatencyMs;
        private double _encoderMs;
        private double _networkMs;
        private double _decoderMs;
        private double _decoderQueueMs;
        private double _clientFps;
        private double _serverFps;
        private double _bitrateMbps;
        private long _packetsLostPerSec;
        private long _packetsLostTotal;
        private int _batteryHmd = -1;
        private bool _hmdPlugged;
        private int _autoIdrCount;
        private DateTime? _lastIdrUtc;
        private DateTime? _lastIdrAttemptUtc;

        public event Action<AlvrTelemetrySnapshot> SnapshotUpdated;
        public event Action<string> ClosedLoopLog;

        public AlvrTelemetryClient(int port = 8082)
        {
            _wsUri = $"ws://127.0.0.1:{port}/api/events";
            _dashboardRequestUri = $"http://127.0.0.1:{port}/api/dashboard-request";
            _http = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
            _http.DefaultRequestHeaders.TryAddWithoutValidation("X-ALVR", "true");
        }

        public void Start()
        {
            if (_cts != null) return;
            _cts = new CancellationTokenSource();
            _loopTask = Task.Run(() => RunLoopAsync(_cts.Token));
        }

        public AlvrTelemetrySnapshot GetSnapshot()
        {
            lock (_lock)
            {
                return new AlvrTelemetrySnapshot
                {
                    Connected = _connected,
                    LastUpdateUtc = _lastUpdateUtc,
                    HasStats = _hasStats,
                    TotalLatencyMs = _totalLatencyMs,
                    EncoderMs = _encoderMs,
                    NetworkMs = _networkMs,
                    DecoderMs = _decoderMs,
                    DecoderQueueMs = _decoderQueueMs,
                    ClientFps = _clientFps,
                    ServerFps = _serverFps,
                    BitrateMbps = _bitrateMbps,
                    PacketsLostPerSec = _packetsLostPerSec,
                    PacketsLostTotal = _packetsLostTotal,
                    BatteryHmd = _batteryHmd,
                    HmdPlugged = _hmdPlugged,
                    AutoIdrCount = _autoIdrCount,
                    LastIdrUtc = _lastIdrUtc
                };
            }
        }

        public async Task<bool> SendInsertIdrAsync(CancellationToken ct = default)
        {
            lock (_lock)
            {
                _lastIdrAttemptUtc = DateTime.UtcNow;
            }
            try
            {
                using var content = new StringContent("\"InsertIdr\"", Encoding.UTF8, "application/json");
                using var resp = await _http.PostAsync(_dashboardRequestUri, content, ct);
                if (resp.IsSuccessStatusCode)
                {
                    lock (_lock)
                    {
                        _lastIdrUtc = DateTime.UtcNow;
                    }
                    return true;
                }
            }
            catch { }
            return false;
        }

        public async Task<bool> SendSessionValuesAsync(IEnumerable<(string Path, JsonNode Value)> updates, CancellationToken ct = default)
        {
            if (updates == null) return false;
            try
            {
                var arr = new JsonArray();
                foreach (var (path, value) in updates)
                {
                    if (string.IsNullOrWhiteSpace(path)) continue;
                    var segs = new JsonArray();
                    foreach (var part in path.Split('.', StringSplitOptions.RemoveEmptyEntries))
                    {
                        segs.Add(new JsonObject { ["Name"] = part });
                    }
                    arr.Add(new JsonObject
                    {
                        ["path"] = segs,
                        ["value"] = value?.DeepClone()
                    });
                }
                if (arr.Count == 0) return false;

                var payload = new JsonObject { ["SetValues"] = arr };
                using var content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json");
                using var resp = await _http.PostAsync(_dashboardRequestUri, content, ct);
                return resp.IsSuccessStatusCode;
            }
            catch
            {
                return false;
            }
        }

        public Task<bool> SendLiveVisualSettingsAsync(
            double sharpening,
            double contrast,
            double brightness,
            double gamma,
            double saturation,
            int? bitrateMbps = null,
            bool? useAdaptiveBitrate = null,
            bool enableColorCorrection = true,
            bool? disableFoveatedEncoding = null,
            CancellationToken ct = default)
        {
            double clampedSharp = Math.Round(Math.Clamp(sharpening, 0.0, 1.0), 3);
            double clampedContrast = Math.Round(Math.Clamp(contrast, -1.0, 1.0), 3);
            double clampedBrightness = Math.Round(Math.Clamp(brightness, -1.0, 1.0), 3);
            // Neutral gamma in ALVR is 1.0 (never allow 0.02!)
            double clampedGamma = Math.Round(Math.Clamp(gamma, 0.5, 2.0), 3);
            double clampedSat = Math.Round(Math.Clamp(saturation, 0.0, 1.0), 3);

            var updates = new List<(string Path, JsonNode Value)>
            {
                ("session_settings.video.color_correction.enabled", JsonValue.Create(enableColorCorrection)),
                ("session_settings.video.color_correction.content.sharpening", JsonValue.Create(clampedSharp)),
                ("session_settings.video.color_correction.content.contrast", JsonValue.Create(clampedContrast)),
                ("session_settings.video.color_correction.content.brightness", JsonValue.Create(clampedBrightness)),
                ("session_settings.video.color_correction.content.gamma", JsonValue.Create(clampedGamma)),
                ("session_settings.video.color_correction.content.saturation", JsonValue.Create(clampedSat)),
                ("session_settings.video.clientside_post_processing.enabled", JsonValue.Create(true)),
                ("session_settings.video.clientside_post_processing.content.super_sampling.variant", JsonValue.Create("Quality")),
                ("session_settings.video.clientside_post_processing.content.sharpening.variant", JsonValue.Create("Disabled"))
            };

            if (bitrateMbps.HasValue)
            {
                int mbps = Math.Clamp(bitrateMbps.Value, 40, 500);
                updates.Add(("session_settings.video.bitrate.mode.ConstantMbps", JsonValue.Create(mbps)));
                updates.Add(("session_settings.video.bitrate.mode.Adaptive.max_throughput_mbps.content", JsonValue.Create(mbps)));
            }

            if (useAdaptiveBitrate.HasValue)
            {
                updates.Add(("session_settings.video.bitrate.mode.variant", JsonValue.Create(useAdaptiveBitrate.Value ? "Adaptive" : "ConstantMbps")));
            }

            if (disableFoveatedEncoding == true)
            {
                updates.Add(("session_settings.video.foveated_encoding.enabled", JsonValue.Create(false)));
                updates.Add(("session_settings.video.clientside_foveation.enabled", JsonValue.Create(false)));
            }

            return SendSessionValuesAsync(updates, ct);
        }

        private async Task RunLoopAsync(CancellationToken ct)
        {
            byte[] recvBuf = new byte[16384];
            while (!ct.IsCancellationRequested)
            {
                using var ws = new ClientWebSocket();
                ws.Options.SetRequestHeader("X-ALVR", "true");
                try
                {
                    using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    connectCts.CancelAfter(TimeSpan.FromSeconds(2));
                    await ws.ConnectAsync(new Uri(_wsUri), connectCts.Token);

                    SetConnected(true);
                    ClosedLoopLog?.Invoke("🔗 تم الربط الحي مع سيرفر ALVR (127.0.0.1:8082) — مراقبة الإطارات والتأخير مفعّلة.");

                    using var ms = new MemoryStream();
                    while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
                    {
                        ms.SetLength(0);
                        WebSocketReceiveResult result;
                        do
                        {
                            result = await ws.ReceiveAsync(new ArraySegment<byte>(recvBuf), ct);
                            if (result.MessageType == WebSocketMessageType.Close) break;
                            ms.Write(recvBuf, 0, result.Count);
                        }
                        while (!result.EndOfMessage && !ct.IsCancellationRequested);

                        if (result.MessageType == WebSocketMessageType.Close) break;
                        if (ms.Length == 0) continue;

                        string json = Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
                        await ProcessEventJsonAsync(json, ct);
                    }
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch
                {
                    // Server offline or restarting; retry quietly
                }
                finally
                {
                    SetConnected(false);
                }

                try { await Task.Delay(2500, ct); } catch (OperationCanceledException) { break; }
            }
        }

        private void SetConnected(bool isConnected)
        {
            bool changed;
            lock (_lock)
            {
                changed = _connected != isConnected;
                _connected = isConnected;
                if (!isConnected)
                {
                    _hasStats = false;
                    _lastGraphStatsUtc = DateTime.MinValue;
                    _totalLatencyMs = 0;
                    _encoderMs = 0;
                    _networkMs = 0;
                    _decoderMs = 0;
                    _decoderQueueMs = 0;
                    _clientFps = 0;
                    _serverFps = 0;
                    _bitrateMbps = 0;
                    _packetsLostPerSec = 0;
                    _packetsLostTotal = 0;
                    _batteryHmd = -1;
                    _hmdPlugged = false;
                }
            }
            if (changed) SnapshotUpdated?.Invoke(GetSnapshot());
        }

        private async Task ProcessEventJsonAsync(string json, CancellationToken ct)
        {
            try
            {
                var root = JsonNode.Parse(json) as JsonObject;
                var eventType = root?["event_type"] as JsonObject;
                if (eventType == null) return;

                string eventId = eventType["id"]?.GetValue<string>();
                JsonObject data = eventType["data"] as JsonObject;

                // Defensive fallback for externally tagged serde format
                if (string.IsNullOrEmpty(eventId))
                {
                    if (eventType["GraphStatistics"] is JsonObject gs) { eventId = "GraphStatistics"; data = gs; }
                    else if (eventType["StatisticsSummary"] is JsonObject ss) { eventId = "StatisticsSummary"; data = ss; }
                }

                if (data == null) return;

                bool triggerIdr = false;
                string idrReason = null;

                if (string.Equals(eventId, "GraphStatistics", StringComparison.Ordinal))
                {
                    double totalS = ReadDouble(data["total_pipeline_latency_s"]);
                    double encS = ReadDouble(data["encoder_s"]);
                    double netS = ReadDouble(data["network_s"]);
                    double decS = ReadDouble(data["decoder_s"]);
                    double decQS = ReadDouble(data["decoder_queue_s"]);
                    double cFps = ReadDouble(data["client_fps"]);
                    double sFps = ReadDouble(data["server_fps"]);
                    double bps = ReadDouble(data["bitrate_bps"]);

                    lock (_lock)
                    {
                        _hasStats = true;
                        _lastUpdateUtc = DateTime.UtcNow;
                        _lastGraphStatsUtc = _lastUpdateUtc;
                        _totalLatencyMs = totalS * 1000.0;
                        _encoderMs = encS * 1000.0;
                        _networkMs = netS * 1000.0;
                        _decoderMs = decS * 1000.0;
                        _decoderQueueMs = decQS * 1000.0;
                        _clientFps = cFps;
                        _serverFps = sFps;
                        if (bps > 0) _bitrateMbps = bps / 1_000_000.0;
                    }

                    SnapshotUpdated?.Invoke(GetSnapshot());
                }
                else if (string.Equals(eventId, "StatisticsSummary", StringComparison.Ordinal))
                {
                    long lostSec = ReadLong(data["packets_lost_per_sec"]);
                    long lostTot = ReadLong(data["packets_lost_total"]);
                    int batt = (int)ReadLong(data["battery_hmd"], -1);
                    bool plugged = ReadBool(data["hmd_plugged"]);
                    double mbps = ReadDouble(data["video_mbits_per_sec"]);
                    double sumTotalMs = ReadDouble(data["total_latency_ms"]);
                    double sumEncMs = ReadDouble(data["encode_latency_ms"]);
                    double sumNetMs = ReadDouble(data["network_latency_ms"]);
                    double sumDecMs = ReadDouble(data["decode_latency_ms"]);

                    lock (_lock)
                    {
                        _hasStats = true;
                        _lastUpdateUtc = DateTime.UtcNow;
                        _packetsLostPerSec = lostSec;
                        _packetsLostTotal = lostTot;
                        if (batt >= 0) _batteryHmd = batt;
                        _hmdPlugged = plugged;
                        bool graphStale = (DateTime.UtcNow - _lastGraphStatsUtc).TotalSeconds > 2.0;
                        if (mbps > 0 && (_bitrateMbps <= 0 || graphStale)) _bitrateMbps = mbps;
                        if ((_totalLatencyMs <= 0 || graphStale) && sumTotalMs > 0) _totalLatencyMs = sumTotalMs;
                        if ((_encoderMs <= 0 || graphStale) && sumEncMs > 0) _encoderMs = sumEncMs;
                        if ((_networkMs <= 0 || graphStale) && sumNetMs > 0) _networkMs = sumNetMs;
                        if ((_decoderMs <= 0 || graphStale) && sumDecMs > 0) _decoderMs = sumDecMs;

                        if (lostSec > 0 && CanTriggerAutoIdr())
                        {
                            triggerIdr = true;
                            idrReason = $"فقدان {lostSec} حزمة/ث";
                        }
                    }

                    SnapshotUpdated?.Invoke(GetSnapshot());
                }

                if (triggerIdr)
                {
                    bool sent = await SendInsertIdrAsync(ct);
                    if (sent)
                    {
                        lock (_lock) { _autoIdrCount++; }
                        ClosedLoopLog?.Invoke($"⚡ [إنعاش تلقائي] أُرسل InsertIdr فوري بسبب {idrReason}.");
                        SnapshotUpdated?.Invoke(GetSnapshot());
                    }
                }
            }
            catch { }
        }

        private bool CanTriggerAutoIdr()
        {
            var last = _lastIdrAttemptUtc ?? _lastIdrUtc;
            return !last.HasValue || (DateTime.UtcNow - last.Value).TotalSeconds >= 3.5;
        }

        private static double ReadDouble(JsonNode node)
        {
            if (node == null) return 0;
            try { return node.GetValue<double>(); } catch { return 0; }
        }

        private static long ReadLong(JsonNode node, long fallback = 0)
        {
            if (node == null) return fallback;
            try { return node.GetValue<long>(); }
            catch
            {
                try { return (long)Math.Round(node.GetValue<double>()); }
                catch { return fallback; }
            }
        }

        private static bool ReadBool(JsonNode node)
        {
            if (node == null) return false;
            try { return node.GetValue<bool>(); } catch { return false; }
        }

        public void Dispose()
        {
            try { _cts?.Cancel(); } catch { }
            try { _loopTask?.Wait(400); } catch { }
            try { _cts?.Dispose(); } catch { }
            try { _http?.Dispose(); } catch { }
        }
    }
}
