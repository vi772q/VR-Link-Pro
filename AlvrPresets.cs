using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace VRLinkPro
{
    public static class AlvrPresets
    {
        public sealed record Preset(string Id, string Label, string Codec, bool Use10Bit, int Mbps, double ServerSharpening, bool ClientPostProcessing, bool Experimental);

        public static readonly IReadOnlyList<Preset> All = new[]
        {
            new Preset("hevc150", "HEVC 10-bit 150 Mbps + حدة 0.12 (مضاد للتموّج)", "Hevc", true, 150, 0.12, true, false),
            new Preset("hevc200", "HEVC 10-bit 200 Mbps + حدة 0.12 (تجريبي)", "Hevc", true, 200, 0.12, true, true),
            new Preset("h264_400", "H.264 8-bit 400 Mbps + حدة 0.12 (تجريبي)", "H264", false, 400, 0.12, true, true),
        };

        private static readonly JsonDocumentOptions DocOpts = new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };

        public static (bool Ok, string Message, List<string> Changed) Apply(string sessionPath, Preset p)
        {
            var changed = new List<string>();
            try
            {
                if (!File.Exists(sessionPath)) return (false, "session.json غير موجود", changed);

                string bak = sessionPath + ".vrlink-preset.bak";
                if (!File.Exists(bak)) File.Copy(sessionPath, bak);

                var root = JsonNode.Parse(File.ReadAllText(sessionPath), null, DocOpts)?.AsObject();
                var video = root?["session_settings"]?["video"] as JsonObject;
                if (video == null) return (false, "بنية session.json غير متوقعة (video)", changed);

                var missing = new List<string>();
                var bm = video["bitrate"]?["mode"] as JsonObject;
                var codec = video["preferred_codec"] as JsonObject;
                var enc = video["encoder_config"] as JsonObject;
                var cc = video["color_correction"]?["content"] as JsonObject;
                var post = video["clientside_post_processing"] as JsonObject;
                var postContent = post?["content"] as JsonObject;

                if (bm == null) missing.Add("video.bitrate.mode");
                if (codec == null) missing.Add("video.preferred_codec");
                if (enc == null || enc["use_10bit"] == null) missing.Add("video.encoder_config.use_10bit");
                if (cc == null || cc["sharpening"] == null) missing.Add("video.color_correction.content.sharpening");
                if (post == null || post["enabled"] == null) missing.Add("video.clientside_post_processing.enabled");
                if (postContent?["super_sampling"] is not JsonObject) missing.Add("video.clientside_post_processing.content.super_sampling");
                if (postContent?["sharpening"] is not JsonObject) missing.Add("video.clientside_post_processing.content.sharpening");
                if (missing.Count > 0) return (false, "مفاتيح ناقصة، لم يُكتب شيء: " + string.Join(", ", missing), changed);

                bm["variant"] = "ConstantMbps";
                bm["ConstantMbps"] = p.Mbps;               changed.Add("bitrate.mode=ConstantMbps " + p.Mbps);
                codec["variant"] = p.Codec;                changed.Add("preferred_codec=" + p.Codec);
                enc["use_10bit"] = p.Use10Bit;             changed.Add("use_10bit=" + p.Use10Bit);
                if (enc["server_overrides_use_10bit"] != null) enc["server_overrides_use_10bit"] = p.Use10Bit;
                if (video["foveated_encoding"] is JsonObject fovObj) { fovObj["enabled"] = false; changed.Add("foveated_encoding=false"); }
                if (video["clientside_foveation"] is JsonObject csfObj) { csfObj["enabled"] = false; changed.Add("clientside_foveation=false"); }
                if (video["color_correction"] is JsonObject ccRoot) ccRoot["enabled"] = true;
                cc["sharpening"] = p.ServerSharpening;     changed.Add("sharpening=" + p.ServerSharpening);
                post["enabled"] = p.ClientPostProcessing;  changed.Add("clientside_post_processing.enabled=" + p.ClientPostProcessing);
                ((JsonObject)postContent["super_sampling"])["variant"] = "Quality";  changed.Add("client_pp.super_sampling=Quality");
                ((JsonObject)postContent["sharpening"])["variant"] = "Disabled";     changed.Add("client_pp.sharpening=Disabled");
                if (root["openvr_config"] is JsonObject ovr)
                {
                    ovr["codec"] = p.Codec == "H264" ? 0 : p.Codec == "Hevc" ? 1 : 2;
                    ovr["use_10bit_encoder"] = p.Use10Bit;
                    ovr["enable_foveated_encoding"] = false;
                    ovr["enable_color_correction"] = true;
                    ovr["sharpening"] = p.ServerSharpening;
                }

                string json = root.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
                string tmp = sessionPath + ".tmp";
                File.WriteAllText(tmp, json, new UTF8Encoding(false));
                File.Move(tmp, sessionPath, true);

                var chk = JsonNode.Parse(File.ReadAllText(sessionPath), null, DocOpts);
                var v = chk?["session_settings"]?["video"];
                bool ok = v?["preferred_codec"]?["variant"]?.GetValue<string>() == p.Codec
                       && v?["bitrate"]?["mode"]?["variant"]?.GetValue<string>() == "ConstantMbps"
                       && v?["bitrate"]?["mode"]?["ConstantMbps"]?.GetValue<int>() == p.Mbps
                       && v?["foveated_encoding"]?["enabled"]?.GetValue<bool>() != true
                       && v?["clientside_foveation"]?["enabled"]?.GetValue<bool>() != true
                       && v?["color_correction"]?["enabled"]?.GetValue<bool>() == true
                       && Math.Abs((v?["color_correction"]?["content"]?["sharpening"]?.GetValue<double>() ?? -1) - p.ServerSharpening) < 0.005
                       && v?["clientside_post_processing"]?["enabled"]?.GetValue<bool>() == p.ClientPostProcessing
                       && v?["clientside_post_processing"]?["content"]?["super_sampling"]?["variant"]?.GetValue<string>() == "Quality"
                       && v?["clientside_post_processing"]?["content"]?["sharpening"]?["variant"]?.GetValue<string>() == "Disabled";
                return ok ? (true, $"طُبّق [{p.Label}] وتم التحقق. نسخة احتياطية: {Path.GetFileName(bak)}", changed)
                          : (false, "كُتب الملف لكن إعادة القراءة لم تطابق، استرجع النسخة الاحتياطية", changed);
            }
            catch (Exception ex) { return (false, "خطأ: " + ex.Message, changed); }
        }
    }
}
