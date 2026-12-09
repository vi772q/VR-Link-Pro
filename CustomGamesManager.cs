using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace VRLinkPro
{
    public sealed class CustomVrGame
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public string ExePath { get; set; } = "";
        public string Arguments { get; set; } = "";
    }

    public sealed class CustomGamesManager
    {
        private readonly string _gamesFile;
        private readonly string _manifestFile;
        private readonly string _steamAppConfigFile;
        private readonly Action<string> _log;

        private static readonly JsonSerializerOptions WriteOpts = new JsonSerializerOptions { WriteIndented = true };
        private static readonly JsonDocumentOptions ReadOpts = new JsonDocumentOptions
        {
            CommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true
        };

        public List<CustomVrGame> Games { get; private set; } = new List<CustomVrGame>();

        public CustomGamesManager(string stateDir, string steamConfigDir, Action<string> log)
        {
            _gamesFile = Path.Combine(stateDir, "vr_custom_games.json");
            _manifestFile = Path.Combine(stateDir, "vrlink_custom_apps.vrmanifest");
            _steamAppConfigFile = string.IsNullOrEmpty(steamConfigDir)
                ? null
                : Path.Combine(steamConfigDir, "appconfig.json");
            _log = log;
            Load();
        }

        public void Load()
        {
            try
            {
                if (!File.Exists(_gamesFile))
                {
                    Games = new List<CustomVrGame>();
                    return;
                }
                var list = JsonSerializer.Deserialize<List<CustomVrGame>>(File.ReadAllText(_gamesFile));
                Games = list ?? new List<CustomVrGame>();
            }
            catch (Exception ex)
            {
                _log("⚠️ تعذرت قراءة قائمة الألعاب المخصصة: " + ex.Message);
                Games = new List<CustomVrGame>();
            }
        }

        public CustomVrGame AddGame(string name, string exePath, string arguments)
        {
            if (string.IsNullOrWhiteSpace(exePath))
                throw new ArgumentException("Executable path cannot be null or empty.", nameof(exePath));

            string normalizedExe = exePath.Trim();
            string cleanName = string.IsNullOrWhiteSpace(name)
                ? Path.GetFileNameWithoutExtension(normalizedExe)
                : name.Trim();
            if (string.IsNullOrWhiteSpace(cleanName))
                cleanName = "Custom VR Game";

            var existing = Games.FirstOrDefault(g => string.Equals(g.ExePath, normalizedExe, StringComparison.OrdinalIgnoreCase));
            if (existing != null)
            {
                existing.Name = cleanName;
                existing.Arguments = (arguments ?? "").Trim();
                SaveAndSyncSteamVr();
                return existing;
            }

            var game = new CustomVrGame
            {
                Id = "vrlinkpro.custom." + Guid.NewGuid().ToString("N").Substring(0, 10),
                Name = cleanName,
                ExePath = normalizedExe,
                Arguments = (arguments ?? "").Trim()
            };
            Games.Add(game);
            SaveAndSyncSteamVr();
            return game;
        }

        public bool RemoveGame(string id)
        {
            int removed = Games.RemoveAll(g => g.Id == id);
            if (removed > 0)
            {
                SaveAndSyncSteamVr();
                return true;
            }
            return false;
        }

        public void SaveAndSyncSteamVr()
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_gamesFile)!);
                File.WriteAllText(_gamesFile, JsonSerializer.Serialize(Games, WriteOpts), new UTF8Encoding(false));
                SyncSteamVrManifest();
            }
            catch (Exception ex)
            {
                _log("❌ فشل حفظ قائمة الألعاب المخصصة: " + ex.Message);
            }
        }

        private void SyncSteamVrManifest()
        {
            try
            {
                var apps = new JsonArray();
                foreach (var g in Games)
                {
                    if (string.IsNullOrWhiteSpace(g.ExePath) || !File.Exists(g.ExePath)) continue;
                    string workDir = Path.GetDirectoryName(g.ExePath) ?? "";
                    var entry = new JsonObject
                    {
                        ["app_key"] = g.Id,
                        ["launch_type"] = "binary",
                        ["binary_path_windows"] = g.ExePath,
                        ["working_directory"] = workDir,
                        ["arguments"] = g.Arguments ?? "",
                        ["is_dashboard_overlay"] = false,
                        ["strings"] = new JsonObject
                        {
                            ["en_us"] = new JsonObject
                            {
                                ["name"] = g.Name,
                                ["description"] = "Added via VR Link Pro"
                            }
                        }
                    };
                    apps.Add(entry);
                }

                var manifest = new JsonObject
                {
                    ["source"] = "builtin",
                    ["applications"] = apps
                };
                File.WriteAllText(_manifestFile, manifest.ToJsonString(WriteOpts), new UTF8Encoding(false));

                if (!string.IsNullOrEmpty(_steamAppConfigFile) && File.Exists(_steamAppConfigFile))
                {
                    string bak = _steamAppConfigFile + ".vrlink.bak";
                    if (!File.Exists(bak)) File.Copy(_steamAppConfigFile, bak);

                    var cfg = JsonNode.Parse(File.ReadAllText(_steamAppConfigFile), null, ReadOpts)?.AsObject();
                    if (cfg != null)
                    {
                        if (cfg["manifest_paths"] is not JsonArray arr)
                        {
                            arr = new JsonArray();
                            cfg["manifest_paths"] = arr;
                        }
                        bool alreadyIn = arr.Any(n => string.Equals(n?.GetValue<string>(), _manifestFile, StringComparison.OrdinalIgnoreCase));
                        if (!alreadyIn)
                        {
                            arr.Add(_manifestFile);
                            File.WriteAllText(_steamAppConfigFile, cfg.ToJsonString(WriteOpts), new UTF8Encoding(false));
                            _log($"🎮 سُجّل ملف ألعابك المخصصة رسمياً داخل SteamVR (appconfig.json).");
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                _log("⚠️ تعذرت مزامنة الألعاب المخصصة مع SteamVR: " + ex.Message);
            }
        }

        public bool LaunchGame(CustomVrGame game)
        {
            if (game == null || !File.Exists(game.ExePath))
            {
                _log($"❌ ملف اللعبة غير موجود: {game?.ExePath}");
                return false;
            }
            try
            {
                var psi = new ProcessStartInfo(game.ExePath)
                {
                    WorkingDirectory = Path.GetDirectoryName(game.ExePath) ?? "",
                    Arguments = game.Arguments ?? "",
                    UseShellExecute = true
                };
                using var p = Process.Start(psi);
                try { if (p != null) p.PriorityClass = ProcessPriorityClass.High; } catch { }
                _log($"🚀 تم تشغيل [{game.Name}] بأولوية High{(string.IsNullOrWhiteSpace(game.Arguments) ? "" : $" ({game.Arguments})")}.");
                return true;
            }
            catch (Exception ex)
            {
                _log($"❌ فشل تشغيل [{game.Name}]: {ex.Message}");
                return false;
            }
        }
    }
}
