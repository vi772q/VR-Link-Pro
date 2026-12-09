using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace VRLinkPro
{
    public sealed class BenchmarkResult
    {
        public string PresetId { get; init; } = "";
        public string PresetLabel { get; init; } = "";
        public bool Completed { get; init; }
        public bool IsStable { get; init; }
        public string VerdictAr { get; init; } = "";
        public int SampleCount { get; init; }
        public double EncAvgMs { get; init; }
        public double EncP95Ms { get; init; }
        public double NetAvgMs { get; init; }
        public double NetP95Ms { get; init; }
        public double DecAvgMs { get; init; }
        public double DecP95Ms { get; init; }
        public double QueueAvgMs { get; init; }
        public double QueueP95Ms { get; init; }
        public double TotalAvgMs { get; init; }
        public double TotalP95Ms { get; init; }
        public double FpsAvg { get; init; }
        public double BitrateAvgMbps { get; init; }
        public long PacketsLostSum { get; init; }
        public double? NvencEncAvgPct { get; init; }
        public string WifiRadioSummary { get; init; } = "غير متاح";
        public string ReportPath { get; init; } = "";
    }

    public static class AlvrBenchmarkRunner
    {
        public static double ComputeMean(IReadOnlyList<double> values)
            => values.Count == 0 ? 0.0 : values.Average();

        public static double ComputeP95(IReadOnlyList<double> values)
        {
            if (values.Count == 0) return 0.0;
            var sorted = values.OrderBy(v => v).ToArray();
            int idx = (int)Math.Ceiling(0.95 * sorted.Length) - 1;
            idx = Math.Clamp(idx, 0, sorted.Length - 1);
            return sorted[idx];
        }

        public static (bool Ok, string Message) RestoreLastPresetBackup(string sessionPath)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(sessionPath))
                    return (false, "مسار session.json غير متاح.");
                string bak = sessionPath + ".vrlink-preset.bak";
                if (!File.Exists(bak))
                    return (false, "لا توجد نسخة احتياطية (.vrlink-preset.bak) بعد.");

                string content = File.ReadAllText(bak, Encoding.UTF8);
                string tmp = sessionPath + ".restore.tmp";
                File.WriteAllText(tmp, content, new UTF8Encoding(false));
                File.Move(tmp, sessionPath, true);

                bool verified = File.Exists(sessionPath) && File.ReadAllText(sessionPath, Encoding.UTF8) == content;
                return verified
                    ? (true, "تمت استعادة آخر إعداد محفوظ (.vrlink-preset.bak) والتحقق من المطابقة.")
                    : (false, "فشل التحقق بعد استعادة النسخة الاحتياطية.");
            }
            catch (Exception ex)
            {
                return (false, "فشلت استعادة النسخة الاحتياطية: " + ex.Message);
            }
        }

        public static async Task<BenchmarkResult> Run60sAsync(
            AlvrPresets.Preset preset,
            AlvrTelemetryClient telemetry,
            string adbExe,
            string reportDir,
            Action<string> onProgress,
            CancellationToken ct,
            int durationSeconds = 60)
        {
            var enc = new List<double>();
            var net = new List<double>();
            var dec = new List<double>();
            var queue = new List<double>();
            var total = new List<double>();
            var fps = new List<double>();
            var bitrate = new List<double>();
            long lostSum = 0;

            var nvencTask = SampleNvencEncAvgAsync(durationSeconds, ct);
            var wifiTask = SampleQuestWifiRadioSanitizedAsync(adbExe);

            for (int sec = 1; sec <= durationSeconds; sec++)
            {
                ct.ThrowIfCancellationRequested();
                await Task.Delay(1000, ct);
                var snap = telemetry.GetSnapshot();
                if (snap.Connected && snap.HasStats)
                {
                    enc.Add(snap.EncoderMs);
                    net.Add(snap.NetworkMs);
                    dec.Add(snap.DecoderMs);
                    queue.Add(snap.DecoderQueueMs);
                    total.Add(snap.TotalLatencyMs);
                    fps.Add(snap.ClientFps);
                    bitrate.Add(snap.BitrateMbps);
                    if (snap.PacketsLostPerSec > 0) lostSum += snap.PacketsLostPerSec;
                }
                if (sec % 5 == 0 || sec == durationSeconds)
                    onProgress?.Invoke($"⏱️ قياس [{preset.Id}]: {sec}/{durationSeconds}ث (عينات: {enc.Count} | فقد: {lostSum})");
            }

            double? nvencAvg = await nvencTask;
            string wifiSummary = await wifiTask;

            double encAvg = ComputeMean(enc), encP95 = ComputeP95(enc);
            double netAvg = ComputeMean(net), netP95 = ComputeP95(net);
            double decAvg = ComputeMean(dec), decP95 = ComputeP95(dec);
            double qAvg = ComputeMean(queue), qP95 = ComputeP95(queue);
            double totAvg = ComputeMean(total), totP95 = ComputeP95(total);
            double fpsAvg = ComputeMean(fps);
            double brAvg = ComputeMean(bitrate);

            bool hasEnough = enc.Count >= Math.Max(10, durationSeconds / 2);
            bool stable = hasEnough
                          && lostSum == 0
                          && decP95 <= 16.0
                          && totP95 <= 58.0
                          && (fpsAvg <= 0 || fpsAvg >= 84.0);

            string verdict;
            if (!hasEnough)
                verdict = $"فيه تقطيع ⚠️ (عينات غير كافية: {enc.Count}/{durationSeconds})";
            else if (stable)
                verdict = "ثابت ✅";
            else
                verdict = $"فيه تقطيع ⚠️ (فقد={lostSum} | p95 كلي={totP95:F1}ms | p95 فك={decP95:F1}ms)";

            string reportPath = Path.Combine(reportDir, "VR_BENCHMARK_REPORT.txt");
            try
            {
                var sb = new StringBuilder();
                sb.AppendLine("------------------------------------------------------------");
                sb.AppendLine($"التاريخ: {DateTime.Now:yyyy-MM-dd HH:mm:ss} | الإعداد: {preset.Id} ({preset.Label})");
                sb.AppendLine($"الحكم: {verdict} | العينات: {enc.Count}/{durationSeconds}");
                sb.AppendLine($"encoder_s (ms): avg={encAvg:F1}, p95={encP95:F1}");
                sb.AppendLine($"network_s (ms): avg={netAvg:F1}, p95={netP95:F1}");
                sb.AppendLine($"decoder_s (ms): avg={decAvg:F1}, p95={decP95:F1}");
                sb.AppendLine($"decoder_queue_s (ms): avg={qAvg:F1}, p95={qP95:F1}");
                sb.AppendLine($"total_latency (ms): avg={totAvg:F1}, p95={totP95:F1} | FPS avg={fpsAvg:F1} | Bitrate avg={brAvg:F1} Mbps");
                sb.AppendLine($"packets_lost_sum: {lostSum}");
                sb.AppendLine($"NVENC enc avg (%): {(nvencAvg.HasValue ? nvencAvg.Value.ToString("F1", CultureInfo.InvariantCulture) + "%" : "غير متاح")}");
                sb.AppendLine($"Wi-Fi Radio (بدون IP/SSID): {wifiSummary}");
                File.AppendAllText(reportPath, sb.ToString(), new UTF8Encoding(false));
            }
            catch { }

            return new BenchmarkResult
            {
                PresetId = preset.Id,
                PresetLabel = preset.Label,
                Completed = true,
                IsStable = stable,
                VerdictAr = verdict,
                SampleCount = enc.Count,
                EncAvgMs = encAvg,
                EncP95Ms = encP95,
                NetAvgMs = netAvg,
                NetP95Ms = netP95,
                DecAvgMs = decAvg,
                DecP95Ms = decP95,
                QueueAvgMs = qAvg,
                QueueP95Ms = qP95,
                TotalAvgMs = totAvg,
                TotalP95Ms = totP95,
                FpsAvg = fpsAvg,
                BitrateAvgMbps = brAvg,
                PacketsLostSum = lostSum,
                NvencEncAvgPct = nvencAvg,
                WifiRadioSummary = wifiSummary,
                ReportPath = reportPath
            };
        }

        private static async Task<double?> SampleNvencEncAvgAsync(int countSeconds, CancellationToken ct)
        {
            try
            {
                var psi = new ProcessStartInfo("nvidia-smi", $"dmon -s u -d 1 -c {countSeconds}")
                {
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                using var p = Process.Start(psi);
                if (p == null) return null;

                var encValues = new List<double>();
                int encColIdx = -1;

                var readTask = Task.Run(async () =>
                {
                    while (!p.StandardOutput.EndOfStream)
                    {
                        string line = await p.StandardOutput.ReadLineAsync();
                        if (string.IsNullOrWhiteSpace(line)) continue;
                        string trimmed = line.Trim();
                        if (trimmed.StartsWith("#"))
                        {
                            var headers = Regex.Split(trimmed.TrimStart('#').Trim(), @"\s+");
                            for (int i = 0; i < headers.Length; i++)
                            {
                                if (headers[i].Equals("enc", StringComparison.OrdinalIgnoreCase))
                                {
                                    encColIdx = i;
                                    break;
                                }
                            }
                            continue;
                        }
                        var cols = Regex.Split(trimmed, @"\s+");
                        int idx = encColIdx >= 0 ? encColIdx : 3; // dmon -s u: gpu sm mem enc dec
                        if (cols.Length > idx && double.TryParse(cols[idx], NumberStyles.Float, CultureInfo.InvariantCulture, out double val))
                            encValues.Add(val);
                    }
                }, ct);

                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeoutCts.CancelAfter(TimeSpan.FromSeconds(countSeconds + 10));
                try { await p.WaitForExitAsync(timeoutCts.Token); }
                catch { try { p.Kill(true); } catch { } }
                try { await readTask; } catch { }

                return encValues.Count > 0 ? encValues.Average() : null;
            }
            catch { return null; }
        }

        public static string ParseWifiRadioSanitized(string dumpsysWifiOutput)
        {
            if (string.IsNullOrWhiteSpace(dumpsysWifiOutput)) return "غير متاح";
            var rssi = Regex.Match(dumpsysWifiOutput, @"RSSI:\s*(-?\d+)");
            var freq = Regex.Match(dumpsysWifiOutput, @"Frequency:\s*(\d+)\s*MHz", RegexOptions.IgnoreCase);
            var link = Regex.Match(dumpsysWifiOutput, @"Link speed:\s*(\d+)\s*Mbps", RegexOptions.IgnoreCase);
            if (!link.Success) link = Regex.Match(dumpsysWifiOutput, @"Tx Link speed:\s*(\d+)\s*Mbps", RegexOptions.IgnoreCase);

            var parts = new List<string>();
            if (link.Success) parts.Add($"سرعة الربط={link.Groups[1].Value} Mbps");
            if (freq.Success) parts.Add($"التردد={freq.Groups[1].Value} MHz");
            if (rssi.Success) parts.Add($"RSSI={rssi.Groups[1].Value} dBm");
            return parts.Count > 0 ? string.Join(" | ", parts) : "غير متصل بواي فاي / غير متاح";
        }

        private static async Task<string> SampleQuestWifiRadioSanitizedAsync(string adbExe)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(adbExe) || !File.Exists(adbExe)) return "adb غير متاح";
                var psi = new ProcessStartInfo(adbExe, "shell dumpsys wifi")
                {
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                using var p = Process.Start(psi);
                if (p == null) return "غير متاح";
                var outTask = p.StandardOutput.ReadToEndAsync();
                using var cts = new CancellationTokenSource(5000);
                try { await p.WaitForExitAsync(cts.Token); } catch { try { p.Kill(true); } catch { } return "مهلة adb انتهت"; }
                string text = await outTask;
                return ParseWifiRadioSanitized(text);
            }
            catch { return "غير متاح"; }
        }
    }
}
