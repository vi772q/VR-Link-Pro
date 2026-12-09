using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.NetworkInformation;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using Microsoft.Win32;
using Windows.Networking.Connectivity;
using Windows.Networking.NetworkOperators;

// VRLinkPro v2 — نسخة مصلّحة (مراجعة سطر بسطر)
// الإصلاحات الرئيسية:
//  1) ALVR: لا تُكتب النتيجة إلا إذا انطبقت كل المفاتيح فعلاً + إعادة قراءة للتحقق + .bak
//  2) SteamVR: لا تعديل أثناء تشغيل SteamVR + نسخة احتياطية + زر استعادة + حذف مفاتيح supersample / maxRecommendedResolution الدائمة
//  3) Hotspot: إيقافه حتى بدون إنترنت + إيقافه عند الإغلاق إذا شغّلناه نحن + كلمة المرور مخفية (زر نسخ)
//  4) أزرار تتعطّل أثناء التنفيذ + try/catch (لا async void يوقع البرنامج)
//  5) قياس البنق عبر System.Net.NetworkInformation.Ping (لا يعتمد على لغة ويندوز) + اسم كرت الواي فاي عبر NetworkInterface
//  6) ملف حالة الاستعادة في LocalAppData (يعمل حتى لو قرص V: غير موجود) + سجل نصي دائم
//  7) مسارات قابلة للضبط عبر vrlink.config.json بجانب الـ exe
//  8) فحص تطابق إصدار ALVR (Dashboard مقابل تطبيق النظارة)
namespace VRLinkPro
{
    public class MainWindow : Window
    {
        private const string HighPerfGuid = "8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c";
        private static readonly JsonDocumentOptions JsonDocOpts = new JsonDocumentOptions
        {
            CommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true
        };

        private readonly string _rootDir;
        private readonly string _adbExe;
        private readonly string _alvrDir;
        private readonly string _alvrExe;
        private readonly string _alvrApk;
        private readonly string _alvrSessionOverride;
        private readonly string _steamVrSettings;
        private readonly string _stateDir;
        private readonly string _logFile;
        private string _afterburnerExe;

        private readonly TextBlock _statusBadge;
        private readonly TextBlock _headerPillText;
        private readonly Border _headerPill;
        private readonly TextBlock _deviceSubText;
        private readonly TextBlock _usbSpeedBanner;
        private readonly TextBlock _connStateText;
        private readonly TextBlock _telemetryText;
        private readonly Border _telemetryBar;
        private readonly TextBlock _wifiInfo;
        private readonly TextBox _logBox;
        private readonly CheckBox _chkKillAfterburner;
        private readonly CheckBox _chkIntraRefresh;
        private readonly CheckBox _chkAdaptiveBitrate;
        private readonly CheckBox _chkUseSgsr;
        private readonly CheckBox _chkUseHotspot;
        private readonly CheckBox _chkUseSteamLink;

        private readonly Border _usbCard;
        private readonly Border _wifiCard;
        private readonly Border _segCodecAv1;
        private readonly Border _segCodecH264;
        private readonly Border _segCodecHevc;
        private readonly TextBlock _segCodecAv1Sub;
        private readonly TextBlock _segCodecH264Sub;
        private readonly TextBlock _segCodecHevcSub;
        private readonly Border _segBalanced;
        private readonly Border _segFast;
        private readonly Border _segMax;
        private readonly TextBlock _segBalancedSub;
        private readonly TextBlock _segFastSub;
        private readonly TextBlock _segMaxSub;
        private readonly TextBlock _qualityHintText;
        private readonly Slider _sldSharpening;
        private readonly TextBlock _txtSharpeningVal;
        private readonly Slider _sldBitrate;
        private readonly TextBlock _txtBitrateVal;
        private readonly Border _visPresetCrystal;
        private readonly Border _visPresetDesktop;
        private readonly Border _visPresetCinema;
        private readonly Border _visPresetComp;
        private readonly TextBlock _abPresetNameText;
        private readonly TextBlock _abVerdictText;
        private readonly Border _advPanel;
        private readonly Border _gamesPanel;
        private readonly Border _diagPanel;
        private readonly TextBlock _advChevron;
        private readonly TextBlock _gamesChevron;
        private readonly TextBlock _diagChevron;
        private readonly StackPanel _steamGamesListPanel;
        private readonly StackPanel _gamesListPanel;
        private readonly ComboBox _cmbGameArgs;
        private readonly CustomGamesManager _customGames;

        private readonly AlvrTelemetryClient _telemetryClient;
        private System.Windows.Threading.DispatcherTimer _statusTimer;
        private System.Windows.Threading.DispatcherTimer _vrExitWatchTimer;
        private bool _wasVrServerRunning;
        private int _vrExitWatchBusy;
        private bool _suppressAutoUnregister;
        private bool _isBusyOperation;
        private int _lifecycleOpActive;
        private readonly System.Threading.SemaphoreSlim _driverRegLock = new(1, 1);
        private string _lastShowLaunchWarning;
        private UsbSpeedDetectionResult _lastUsbSpeed = new();
        private readonly object _telemetryUiLock = new();
        private DateTime _lastTelemetryUiUpdate = DateTime.MinValue;
        private bool _lastTelemetryConnected;
        private bool _lastTelemetryHasStats;
        private int _lastTelemetryIdrCount;

        private readonly record struct SteamVrGame(string AppId, string Name, string LaunchUrl);

        private bool _useUsb = false; // Wi-Fi 6 LAN افتراضي للتفوّق البصري (مع حماية USB 2.0/3.x التلقائية)
        private int _codecIdx = 2;    // 0=AV1 8-bit Safe, 1=H.264+ Razor, 2=HEVC 10-bit Balanced (الافتراضي المستقر)
        private int _qualityIdx = 1;  // 0=متوازن, 1=سريع, 2=أقصى جودة
        private int _visualPresetIdx = 0; // 0=Crystal Sharp, 1=Desktop Share, 2=Cinema Rich, 3=Competitive
        private double _liveSharpening = 0.12;
        private double _liveContrast = 0.03;
        private double _liveBrightness = 0.0;
        private double _liveGamma = 1.02;
        private double _liveSaturation = 0.54;
        private bool _syncingSliders;

        private readonly record struct PresetSpec(
            string Name,
            string CodecVariant,
            string CodecLabel,
            bool Use10Bit,
            int BitrateMbps,
            double RenderScale,
            double EncodeScale,
            int EncodeWidth,
            int StreamFormatWidth,
            double Sharp,
            bool ClampedForUsb2,
            string NvencPreset,
            string NvencMultiPass,
            int NvencPresetId,
            int NvencMultiPassId);

        private string _originalPowerSchemeGuid = null;
        private bool _boostActive = false;
        private bool _autoConfigDisabledByUs = false;
        private string _wlanInterfaceName = null;
        private bool _hotspotStartedByUs = false;
        private bool _killedAfterburner = false;
        private string _lastPassphrase = null;

        private string RecoveryStateFile => Path.Combine(_stateDir, ".vrlink_state.json");

        public MainWindow()
        {
            _stateDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VRLinkPro");
            try { Directory.CreateDirectory(_stateDir); } catch { }
            _logFile = Path.Combine(_stateDir, "vrlink.log");

            var cfg = LoadConfig();
            _rootDir = Cfg(cfg, "rootDir") ?? ResolveRootDir();
            _alvrDir = Cfg(cfg, "alvrDir") ?? Path.Combine(_rootDir, "alvr");
            _adbExe = Cfg(cfg, "adbExe") ?? Path.Combine(_rootDir, "adb", "platform-tools", "adb.exe");
            _alvrExe = Path.Combine(_alvrDir, "ALVR Dashboard.exe");
            _alvrApk = Cfg(cfg, "alvrApk") ?? Path.Combine(_alvrDir, "alvr_client_android.apk");
            _alvrSessionOverride = Cfg(cfg, "alvrSessionJson");
            _steamVrSettings = Cfg(cfg, "steamVrSettings") ?? ResolveSteamVrSettingsPath();
            _afterburnerExe = Cfg(cfg, "afterburnerExe") ?? ResolveAfterburnerPath();
            string steamCfgDir = !string.IsNullOrEmpty(_steamVrSettings) ? Path.GetDirectoryName(_steamVrSettings) : null;
            _customGames = new CustomGamesManager(_stateDir, steamCfgDir, msg => Log(msg));

            Title = "VR Link Pro";
            Width = 940;
            Height = 680;
            MinWidth = 860;
            MinHeight = 640;
            WindowStyle = WindowStyle.None;
            AllowsTransparency = false;
            ResizeMode = ResizeMode.CanResize;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            FlowDirection = FlowDirection.RightToLeft;
            FontFamily = new FontFamily("Segoe UI");
            Foreground = Brushes.White;
            Background = new RadialGradientBrush(Color.FromRgb(16, 32, 54), Color.FromRgb(8, 13, 24))
            {
                GradientOrigin = new Point(0.5, 0.1),
                Center = new Point(0.5, 0.1),
                RadiusX = 0.85,
                RadiusY = 0.85
            };

            var outerGrid = new Grid();
            outerGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(36) });
            outerGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

            // ─── Custom Dark Title Bar ───
            var titleBar = new Grid
            {
                Background = new SolidColorBrush(Color.FromArgb(140, 6, 10, 18)),
                FlowDirection = FlowDirection.LeftToRight
            };
            titleBar.MouseLeftButtonDown += (_, e) => { if (e.ClickCount == 1) DragMove(); };
            titleBar.Children.Add(new TextBlock
            {
                Text = "VR Link Pro",
                Foreground = new SolidColorBrush(Color.FromRgb(203, 213, 225)),
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(14, 0, 0, 0)
            });
            var winBtns = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
            winBtns.Children.Add(MakeChromeBtn("—", () => WindowState = WindowState.Minimized));
            winBtns.Children.Add(MakeChromeBtn("✕", () => Close(), isClose: true));
            titleBar.Children.Add(winBtns);
            Grid.SetRow(titleBar, 0);
            outerGrid.Children.Add(titleBar);

            // ─── Scrollable Content Area ───
            var scroll = new ScrollViewer
            {
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
            };
            Grid.SetRow(scroll, 1);

            var page = new StackPanel
            {
                MaxWidth = 860,
                Margin = new Thickness(34, 20, 34, 24)
            };

            // ─── Top Brand Header + Live Status Pill ───
            var headerGrid = new Grid { Margin = new Thickness(0, 0, 0, 20) };
            headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var brandStack = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            brandStack.Children.Add(new Border
            {
                Width = 44,
                Height = 44,
                CornerRadius = new CornerRadius(12),
                Background = new SolidColorBrush(Color.FromRgb(14, 39, 60)),
                BorderBrush = new SolidColorBrush(Color.FromRgb(30, 68, 100)),
                BorderThickness = new Thickness(1),
                Margin = new Thickness(0, 0, 12, 0),
                Child = new TextBlock
                {
                    Text = "🥽",
                    FontSize = 20,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                }
            });
            var titleStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            titleStack.Children.Add(new TextBlock
            {
                Text = "VR Link Pro",
                FontSize = 22,
                FontWeight = FontWeights.Bold,
                Foreground = Brushes.White
            });
            titleStack.Children.Add(new TextBlock
            {
                Text = "تشغيل الواقع الافتراضي بخطوات بسيطة",
                FontSize = 12.5,
                Foreground = new SolidColorBrush(Color.FromRgb(148, 163, 184))
            });
            brandStack.Children.Add(titleStack);
            Grid.SetColumn(brandStack, 0);
            headerGrid.Children.Add(brandStack);

            _headerPillText = new TextBlock
            {
                Text = "●  جاري الفحص...",
                FontSize = 12.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(Color.FromRgb(148, 163, 184)),
                VerticalAlignment = VerticalAlignment.Center
            };
            _headerPill = new Border
            {
                Background = new SolidColorBrush(Color.FromRgb(11, 42, 35)),
                BorderBrush = new SolidColorBrush(Color.FromRgb(20, 83, 65)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(16, 8, 16, 8),
                VerticalAlignment = VerticalAlignment.Center,
                Child = _headerPillText
            };
            Grid.SetColumn(_headerPill, 1);
            headerGrid.Children.Add(_headerPill);
            page.Children.Add(headerGrid);

            // ─── Unified Main Glass Card ───
            var mainCard = new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(225, 13, 21, 36)),
                BorderBrush = new SolidColorBrush(Color.FromRgb(32, 49, 77)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(16),
                Padding = new Thickness(24, 20, 24, 20)
            };
            var cardStack = new StackPanel();

            // 1. Device Status Row
            var devRow = new Grid { Margin = new Thickness(0, 0, 0, 16) };
            devRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            devRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var devInfo = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            devInfo.Children.Add(new Border
            {
                Width = 36,
                Height = 36,
                CornerRadius = new CornerRadius(9),
                Background = new SolidColorBrush(Color.FromRgb(21, 32, 52)),
                BorderBrush = new SolidColorBrush(Color.FromRgb(42, 60, 90)),
                BorderThickness = new Thickness(1),
                Margin = new Thickness(0, 0, 12, 0),
                Child = new TextBlock { Text = "🖥️", FontSize = 15, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center }
            });
            var devText = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            devText.Children.Add(new TextBlock { Text = "Meta Quest 3S", FontSize = 14.5, FontWeight = FontWeights.Bold, Foreground = Brushes.White });
            _deviceSubText = new TextBlock { Text = "جاري فحص اتصال النظارة بالكمبيوتر...", FontSize = 12, Foreground = new SolidColorBrush(Color.FromRgb(148, 163, 184)) };
            devText.Children.Add(_deviceSubText);
            _usbSpeedBanner = new TextBlock
            {
                Text = "",
                FontSize = 11.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(Color.FromRgb(251, 191, 36)),
                Visibility = Visibility.Collapsed,
                Margin = new Thickness(0, 2, 0, 0),
                TextWrapping = TextWrapping.Wrap
            };
            devText.Children.Add(_usbSpeedBanner);
            devInfo.Children.Add(devText);
            Grid.SetColumn(devInfo, 0);
            devRow.Children.Add(devInfo);

            var connRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            connRow.Children.Add(new TextBlock { Text = "حالة الاتصال: ", FontSize = 12.5, Foreground = new SolidColorBrush(Color.FromRgb(148, 163, 184)) });
            _connStateText = new TextBlock { Text = "جاري الفحص...", FontSize = 12.5, FontWeight = FontWeights.Bold, Foreground = new SolidColorBrush(Color.FromRgb(148, 163, 184)) };
            connRow.Children.Add(_connStateText);
            Grid.SetColumn(connRow, 1);
            devRow.Children.Add(connRow);
            cardStack.Children.Add(devRow);

            // Divider
            cardStack.Children.Add(new Border { Height = 1, Background = new SolidColorBrush(Color.FromRgb(27, 41, 66)), Margin = new Thickness(0, 0, 0, 18) });

            // 2. Primary 3-Button Action Row (ابدأ بالكيبل | ابدأ لاسلكي | إيقاف وإرجاع كل شيء)
            var mainActionsGrid = new UniformGrid { Columns = 3, Margin = new Thickness(0, 0, 0, 14) };

            var startCableBtn = MakeStyledButton("🔌  ابدأ بالكيبل", Color.FromRgb(14, 165, 233), Color.FromRgb(56, 189, 248), 52, 14.5, () => StartByModeAsync(useUsb: true));
            startCableBtn.Margin = new Thickness(0, 0, 6, 0);
            startCableBtn.ToolTip = "يشغّل جلسة ALVR السلكية عبر ALVR الأصلي (wired_client_autolaunch=true) بدون adb forward/monkey يدوي";
            mainActionsGrid.Children.Add(startCableBtn);

            var startWifiBtn = MakeStyledButton("📡  ابدأ لاسلكي", Color.FromRgb(13, 148, 136), Color.FromRgb(20, 184, 166), 52, 14.5, () => StartByModeAsync(useUsb: false));
            startWifiBtn.Margin = new Thickness(6, 0, 6, 0);
            startWifiBtn.ToolTip = "يشغّل جلسة ALVR اللاسلكية عبر Wi-Fi 6 LAN مع التحقق الفعلي من فتح السيرفر";
            mainActionsGrid.Children.Add(startWifiBtn);

            var stopAllBtn = MakeStyledButton("🛑  إيقاف وإرجاع كل شيء", Color.FromRgb(185, 28, 28), Color.FromRgb(220, 38, 38), 52, 14, () => StopAndRestoreAllAsync());
            stopAllBtn.Margin = new Thickness(6, 0, 0, 0);
            stopAllBtn.ToolTip = "يغلق SteamVR و ALVR بلطف، ويتحقق من إلغاء تسجيل تعريف ALVR، ويستعيد خطة الطاقة وإعدادات الشبكة";
            mainActionsGrid.Children.Add(stopAllBtn);

            cardStack.Children.Add(mainActionsGrid);

            _statusBadge = new TextBlock
            {
                Text = "●  اختر ابدأ بالكيبل أو ابدأ لاسلكي (الخيارات المتقدمة مخفية بالأسفل)",
                FontSize = 12,
                Foreground = new SolidColorBrush(Color.FromRgb(148, 163, 184)),
                HorizontalAlignment = HorizontalAlignment.Center,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 12)
            };
            cardStack.Children.Add(_statusBadge);

            // Live Closed-Loop Telemetry Strip (127.0.0.1:8082)
            _telemetryText = new TextBlock
            {
                Text = "📡 القياس الحي (8082): بانتظار بدء بث ALVR...",
                FontSize = 11.5,
                Foreground = new SolidColorBrush(Color.FromRgb(148, 163, 184)),
                HorizontalAlignment = HorizontalAlignment.Center,
                TextWrapping = TextWrapping.Wrap
            };
            _telemetryBar = new Border
            {
                Background = new SolidColorBrush(Color.FromRgb(9, 17, 30)),
                BorderBrush = new SolidColorBrush(Color.FromRgb(25, 42, 68)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(12, 8, 12, 8),
                Margin = new Thickness(0, 0, 0, 16),
                Child = _telemetryText
            };
            cardStack.Children.Add(_telemetryBar);

            // 5. Three Collapsible Accordion Buttons (Advanced Settings | Custom VR Games | Logs & Diagnostics)
            var accGrid = new UniformGrid { Columns = 3 };
            var advToggle = MakeAccordionHeader("إعدادات متقدمة", out _advChevron);
            advToggle.Margin = new Thickness(0, 0, 6, 0);
            var gamesToggle = MakeAccordionHeader("🎮 مكتبة ألعابي", out _gamesChevron);
            gamesToggle.Margin = new Thickness(6, 0, 6, 0);
            var diagToggle = MakeAccordionHeader("السجل والتشخيص", out _diagChevron);
            diagToggle.Margin = new Thickness(6, 0, 0, 0);
            accGrid.Children.Add(advToggle);
            accGrid.Children.Add(gamesToggle);
            accGrid.Children.Add(diagToggle);
            cardStack.Children.Add(accGrid);

            // Collapsible Panel 1: Advanced Settings (All audited v2 controls + hidden mode/codec/quality controls)
            _advPanel = new Border
            {
                Visibility = Visibility.Collapsed,
                Background = new SolidColorBrush(Color.FromRgb(9, 15, 27)),
                BorderBrush = new SolidColorBrush(Color.FromRgb(30, 46, 74)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(12),
                Padding = new Thickness(16),
                Margin = new Thickness(0, 12, 0, 0)
            };
            var advStack = new StackPanel();

            // Advanced Mode / Codec / Quality Selectors (hidden by default inside Advanced Settings)
            advStack.Children.Add(MakeStepHeader("1", "طريقة الاتصال الافتراضية", "تُحدَّد تلقائياً من الزرين الرئيسيين"));
            var modeGrid = new UniformGrid { Columns = 2, Margin = new Thickness(0, 8, 0, 14) };
            _wifiCard = MakeModeCard("Wi-Fi 6 LAN", "ALVR UDP مباشر + CBR + DSCP EF", "📡", "لاسلكي", () => SelectMode(false));
            _wifiCard.Margin = new Thickness(0, 0, 8, 0);
            _usbCard = MakeModeCard("USB", "سلكي ALVR الأصلي (wired_client_autolaunch)", "🔌", "سلكي", () => SelectMode(true));
            _usbCard.Margin = new Thickness(8, 0, 0, 0);
            modeGrid.Children.Add(_wifiCard);
            modeGrid.Children.Add(_usbCard);
            advStack.Children.Add(modeGrid);

            advStack.Children.Add(MakeStepHeader("2", "محرك الترميز (RTX 4080S + Quest 3S)", "NVENC P5 FullRes + CAS"));
            var codecContainer = new Border
            {
                Background = new SolidColorBrush(Color.FromRgb(9, 15, 27)),
                BorderBrush = new SolidColorBrush(Color.FromRgb(30, 46, 74)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(4),
                Margin = new Thickness(0, 8, 0, 14)
            };
            var codecGrid = new UniformGrid { Columns = 3 };
            _segCodecAv1 = MakeSegmentItem("AV1 8-bit Safe", "150M CBR", out _segCodecAv1Sub, () => SelectCodec(0));
            _segCodecH264 = MakeSegmentItem("H.264+ Razor", "420M CBR", out _segCodecH264Sub, () => SelectCodec(1));
            _segCodecHevc = MakeSegmentItem("HEVC 10-bit Balanced", "150M CBR", out _segCodecHevcSub, () => SelectCodec(2));
            codecGrid.Children.Add(_segCodecAv1);
            codecGrid.Children.Add(_segCodecH264);
            codecGrid.Children.Add(_segCodecHevc);
            codecContainer.Child = codecGrid;
            advStack.Children.Add(codecContainer);

            advStack.Children.Add(MakeStepHeader("3", "جودة البث والبت ريت", "جاري قراءة دقة session.json...", out _qualityHintText));
            var segContainer = new Border
            {
                Background = new SolidColorBrush(Color.FromRgb(9, 15, 27)),
                BorderBrush = new SolidColorBrush(Color.FromRgb(30, 46, 74)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(4),
                Margin = new Thickness(0, 8, 0, 14)
            };
            var segGrid = new UniformGrid { Columns = 3 };
            _segBalanced = MakeSegmentItem("متوازن", "120 Mbps", out _segBalancedSub, () => SelectQuality(0));
            _segFast = MakeSegmentItem("سريع", "150 Mbps", out _segFastSub, () => SelectQuality(1));
            _segMax = MakeSegmentItem("أقصى جودة", "180 Mbps", out _segMaxSub, () => SelectQuality(2));
            segGrid.Children.Add(_segBalanced);
            segGrid.Children.Add(_segFast);
            segGrid.Children.Add(_segMax);
            segContainer.Child = segGrid;
            advStack.Children.Add(segContainer);

            var desktopShareBtn = MakeStyledButton("🖥️  وضع الشير وسطح المكتب الفائق", Color.FromRgb(13, 148, 136), Color.FromRgb(20, 184, 166), 38, 12.5, () => ActivateDesktopShareModeAsync());
            desktopShareBtn.Margin = new Thickness(0, 0, 0, 12);
            desktopShareBtn.ToolTip = "يضبط HEVC 10-bit 180Mbps CBR + حدة نصوص CAS 0.18 (مضاد للتموّج) + SteamVR Overlay High";
            advStack.Children.Add(desktopShareBtn);
            _wifiInfo = new TextBlock
            {
                Text = "📡 حالة Windows Mobile Hotspot ستظهر هنا",
                FontSize = 12,
                Foreground = new SolidColorBrush(Color.FromRgb(134, 239, 172)),
                Margin = new Thickness(0, 0, 0, 10),
                TextWrapping = TextWrapping.Wrap
            };
            advStack.Children.Add(_wifiInfo);

            _chkKillAfterburner = new CheckBox
            {
                Content = "إيقاف MSI Afterburner / RTSS مؤقتاً (اختياري — يعيد المراوح للوضع الافتراضي)",
                IsChecked = false,
                Foreground = new SolidColorBrush(Color.FromRgb(253, 224, 71)),
                FontSize = 11.5,
                Margin = new Thickness(2, 0, 2, 10)
            };
            advStack.Children.Add(_chkKillAfterburner);

            _chkIntraRefresh = new CheckBox
            {
                Content = "تفعيل NVENC Intra-Refresh (للشبكات الضعيفة فقط — يقلل الحدة ~2–3 dB على Wi-Fi 6 النظيف)",
                IsChecked = false,
                Foreground = new SolidColorBrush(Color.FromRgb(253, 186, 116)),
                FontSize = 11.5,
                Margin = new Thickness(2, 0, 2, 8)
            };
            advStack.Children.Add(_chkIntraRefresh);

            _chkAdaptiveBitrate = new CheckBox
            {
                Content = "استخدام بت ريت تكيّفي (Adaptive) بدل الثابت (CBR) في وضع Wi-Fi",
                IsChecked = false,
                Foreground = new SolidColorBrush(Color.FromRgb(125, 211, 252)),
                FontSize = 11.5,
                Margin = new Thickness(2, 0, 2, 8)
            };
            _chkAdaptiveBitrate.Checked += (_, _) => UpdatePresetLabels();
            _chkAdaptiveBitrate.Unchecked += (_, _) => UpdatePresetLabels();
            advStack.Children.Add(_chkAdaptiveBitrate);

            // Stage 2: A/B Preset Comparison Runner (AlvrPresets + 60s Benchmark + Rollback)
            var abCard = new Border
            {
                Background = new SolidColorBrush(Color.FromRgb(12, 22, 38)),
                BorderBrush = new SolidColorBrush(Color.FromRgb(30, 58, 95)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(12),
                Margin = new Thickness(0, 4, 0, 12)
            };
            var abStack = new StackPanel();
            abStack.Children.Add(new TextBlock
            {
                Text = "🧪 مشغّل المقارنة (A/B) — تطبيق إعداد + قياس 60 ثانية + إرجاع تلقائي عند الفشل",
                FontSize = 12,
                FontWeight = FontWeights.Bold,
                Foreground = new SolidColorBrush(Color.FromRgb(52, 211, 153)),
                Margin = new Thickness(0, 0, 0, 8)
            });

            var abBtnRow = new UniformGrid { Columns = 4, Margin = new Thickness(0, 0, 0, 8) };
            abBtnRow.Children.Add(MakeButton("1) hevc150\n150M 10-bit", Color.FromRgb(15, 118, 110), () => RunAbPresetTestAsync(AlvrPresets.All[0])));
            abBtnRow.Children.Add(MakeButton("2) hevc200\n200M تجريبي", Color.FromRgb(2, 132, 199), () => RunAbPresetTestAsync(AlvrPresets.All[1])));
            abBtnRow.Children.Add(MakeButton("3) h264_400\n400M تجريبي", Color.FromRgb(124, 58, 237), () => RunAbPresetTestAsync(AlvrPresets.All[2])));
            abBtnRow.Children.Add(MakeButton("↩️ إرجاع آخر\nإعداد (.bak)", Color.FromRgb(71, 85, 105), () => RestoreLastAlvrPresetAsync()));
            abStack.Children.Add(abBtnRow);

            _abPresetNameText = new TextBlock
            {
                Text = "الإعداد المختبَر: لم يُشغَّل اختبار A/B بعد",
                FontSize = 11.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(Color.FromRgb(226, 232, 240)),
                Margin = new Thickness(2, 0, 2, 2)
            };
            _abVerdictText = new TextBlock
            {
                Text = "الحكم: بانتظار بدء اختبار 60 ثانية (ابدأ بـ hevc150 ثم hevc200 ثم h264_400)",
                FontSize = 11.5,
                Foreground = new SolidColorBrush(Color.FromRgb(148, 163, 184)),
                Margin = new Thickness(2, 0, 2, 0)
            };
            abStack.Children.Add(_abPresetNameText);
            abStack.Children.Add(_abVerdictText);
            abCard.Child = abStack;
            advStack.Children.Add(abCard);

            // Live Visual Calibration Studio (Port 8082)
            var calCard = new Border
            {
                Background = new SolidColorBrush(Color.FromRgb(12, 22, 38)),
                BorderBrush = new SolidColorBrush(Color.FromRgb(30, 58, 95)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(12),
                Margin = new Thickness(0, 4, 0, 12)
            };
            var calStack = new StackPanel();
            calStack.Children.Add(new TextBlock
            {
                Text = "🎨 استوديو المعايرة البصرية الحية (تطبيق فوري عبر 127.0.0.1:8082 بدون إعادة تشغيل)",
                FontSize = 12,
                FontWeight = FontWeights.Bold,
                Foreground = new SolidColorBrush(Color.FromRgb(56, 189, 248)),
                Margin = new Thickness(0, 0, 0, 8)
            });

            var visPresetGrid = new UniformGrid { Columns = 4, Margin = new Thickness(0, 0, 0, 10) };
            _visPresetCrystal = MakeCompactSegmentItem("وضوح فائق", "Crystal", () => SelectVisualPreset(0));
            _visPresetDesktop = MakeCompactSegmentItem("شير / مكتب", "Desktop", () => SelectVisualPreset(1));
            _visPresetCinema = MakeCompactSegmentItem("سينمائي", "Cinema", () => SelectVisualPreset(2));
            _visPresetComp = MakeCompactSegmentItem("تنافسي", "Low-Lat", () => SelectVisualPreset(3));
            visPresetGrid.Children.Add(_visPresetCrystal);
            visPresetGrid.Children.Add(_visPresetDesktop);
            visPresetGrid.Children.Add(_visPresetCinema);
            visPresetGrid.Children.Add(_visPresetComp);
            calStack.Children.Add(visPresetGrid);

            var sharpRow = new Grid { Margin = new Thickness(0, 0, 0, 8) };
            sharpRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(130) });
            sharpRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            sharpRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(60) });
            sharpRow.Children.Add(new TextBlock { Text = "الحدة (CAS):", FontSize = 11.5, Foreground = new SolidColorBrush(Color.FromRgb(203, 213, 225)), VerticalAlignment = VerticalAlignment.Center });
            _sldSharpening = new Slider { Minimum = 0.0, Maximum = 0.60, Value = 0.12, TickFrequency = 0.02, IsSnapToTickEnabled = true, VerticalAlignment = VerticalAlignment.Center, FlowDirection = FlowDirection.LeftToRight };
            Grid.SetColumn(_sldSharpening, 1);
            sharpRow.Children.Add(_sldSharpening);
            _txtSharpeningVal = new TextBlock { Text = "0.12", FontSize = 11.5, FontWeight = FontWeights.Bold, Foreground = new SolidColorBrush(Color.FromRgb(56, 189, 248)), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(_txtSharpeningVal, 2);
            sharpRow.Children.Add(_txtSharpeningVal);
            _sldSharpening.ValueChanged += (_, e) =>
            {
                if (_syncingSliders) return;
                _liveSharpening = Math.Round(e.NewValue, 2);
                _txtSharpeningVal.Text = $"{_liveSharpening:F2}";
            };
            calStack.Children.Add(sharpRow);

            var brRow = new Grid { Margin = new Thickness(0, 0, 0, 10) };
            brRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(130) });
            brRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            brRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(60) });
            brRow.Children.Add(new TextBlock { Text = "البت ريت الحي:", FontSize = 11.5, Foreground = new SolidColorBrush(Color.FromRgb(203, 213, 225)), VerticalAlignment = VerticalAlignment.Center });
            _sldBitrate = new Slider { Minimum = 80, Maximum = 500, Value = 150, TickFrequency = 10, IsSnapToTickEnabled = true, VerticalAlignment = VerticalAlignment.Center, FlowDirection = FlowDirection.LeftToRight };
            Grid.SetColumn(_sldBitrate, 1);
            brRow.Children.Add(_sldBitrate);
            _txtBitrateVal = new TextBlock { Text = "150M", FontSize = 11.5, FontWeight = FontWeights.Bold, Foreground = new SolidColorBrush(Color.FromRgb(52, 211, 153)), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(_txtBitrateVal, 2);
            brRow.Children.Add(_txtBitrateVal);
            _sldBitrate.ValueChanged += (_, e) =>
            {
                if (_syncingSliders) return;
                _txtBitrateVal.Text = $"{(int)Math.Round(e.NewValue)}M";
            };
            calStack.Children.Add(brRow);

            var applyLiveBtn = MakeStyledButton("⚡ تطبيق المعايرة الحية الآن (8082 / session.json)", Color.FromRgb(14, 116, 144), Color.FromRgb(6, 182, 212), 34, 12, () => ApplyLiveCalibrationAsync());
            calStack.Children.Add(applyLiveBtn);
            calCard.Child = calStack;
            advStack.Children.Add(calCard);

            _chkUseSgsr = new CheckBox
            {
                Content = "تفعيل تحسين الحواف SGSR داخل النظارة (video.upscaling — اختياري)",
                IsChecked = false,
                Foreground = new SolidColorBrush(Color.FromRgb(167, 243, 208)),
                FontSize = 11.5,
                Margin = new Thickness(2, 0, 2, 8)
            };
            advStack.Children.Add(_chkUseSgsr);

            _chkUseHotspot = new CheckBox
            {
                Content = "تشغيل Windows Mobile Hotspot مع Wi-Fi (اختياري — شبكتك المحلية Wi-Fi 6 أسرع مباشرة)",
                IsChecked = false,
                Foreground = new SolidColorBrush(Color.FromRgb(203, 213, 225)),
                FontSize = 11.5,
                Margin = new Thickness(2, 0, 2, 8)
            };
            advStack.Children.Add(_chkUseHotspot);

            _chkUseSteamLink = new CheckBox
            {
                Content = "استخدام Steam Link الرسمي بدل ALVR في وضع Wi-Fi (يعزل تعريف ALVR تلقائياً)",
                IsChecked = false,
                Foreground = new SolidColorBrush(Color.FromRgb(203, 213, 225)),
                FontSize = 11.5,
                Margin = new Thickness(2, 0, 2, 10)
            };
            _chkUseSteamLink.Checked += (_, _) => UpdatePresetLabels();
            _chkUseSteamLink.Unchecked += (_, _) => UpdatePresetLabels();
            advStack.Children.Add(_chkUseSteamLink);

            var advRow1 = new UniformGrid { Columns = 4, Margin = new Thickness(0, 0, 0, 8) };
            advRow1.Children.Add(MakeButton("⚡ وضع اللعب (Boost)", Color.FromRgb(234, 88, 12), () => ToggleVrBoostAsync(true)));
            advRow1.Children.Add(MakeButton("🔄 استعادة الإعدادات", Color.FromRgb(71, 85, 105), () => ToggleVrBoostAsync(false)));
            advRow1.Children.Add(MakeButton("📲 تثبيت ALVR", Color.FromRgb(51, 65, 85), () => InstallApkAsync()));
            advRow1.Children.Add(MakeButton("🛡️ الجدار الناري", Color.FromRgb(15, 118, 110), () => EnsureFirewallRulesAsync()));
            advStack.Children.Add(advRow1);

            var advRow2 = new UniformGrid { Columns = 4 };
            advRow2.Children.Add(MakeButton("🔇 تعطيل فحص Wi-Fi", Color.FromRgb(217, 119, 6), () => SetWlanAutoConfigAsync(false)));
            advRow2.Children.Add(MakeButton("🛑 إيقاف Hotspot", Color.FromRgb(185, 28, 28), () => SetHotspotAsync(false)));
            advRow2.Children.Add(MakeSyncButton("📋 نسخ كلمة المرور", Color.FromRgb(51, 65, 85), () => CopyPassphrase()));
            advRow2.Children.Add(MakeSyncButton("↩️ استعادة SteamVR", Color.FromRgb(51, 65, 85), () => RestoreSteamVrSettings()));
            advStack.Children.Add(advRow2);
            _advPanel.Child = advStack;
            cardStack.Children.Add(_advPanel);

            // Collapsible Panel 2: Logs & Diagnostics
            _diagPanel = new Border
            {
                Visibility = Visibility.Collapsed,
                Background = new SolidColorBrush(Color.FromRgb(9, 15, 27)),
                BorderBrush = new SolidColorBrush(Color.FromRgb(30, 46, 74)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(12),
                Padding = new Thickness(16),
                Margin = new Thickness(0, 12, 0, 0)
            };
            var diagStack = new StackPanel();
            var diagBtns = new UniformGrid { Columns = 4, Margin = new Thickness(0, 0, 0, 8) };
            diagBtns.Children.Add(MakeButton("📊 فحص ALVR والنظارة", Color.FromRgb(15, 118, 110), () => RunLiveDiagnosticAsync()));
            diagBtns.Children.Add(MakeButton("⚡ إنعاش الإطار (IDR)", Color.FromRgb(217, 119, 6), () => TriggerManualIdrAsync()));
            diagBtns.Children.Add(MakeSyncButton("🚀 فتح ALVR Dashboard", Color.FromRgb(79, 70, 229), () => LaunchAlvr()));
            diagBtns.Children.Add(MakeButton("🎮 فتح SteamVR", Color.FromRgb(37, 99, 235), () => LaunchSteamVrAsync()));
            diagStack.Children.Add(diagBtns);

            var repairSteamBtn = MakeStyledButton("🔄 إصلاح وإنعاش Steam (فك تعليق LAUNCHING وتصفير AttemptingInit)", Color.FromRgb(180, 83, 9), Color.FromRgb(217, 119, 6), 36, 12, () => RepairAndRefreshSteamAsync());
            repairSteamBtn.Margin = new Thickness(0, 0, 0, 10);
            diagStack.Children.Add(repairSteamBtn);

            _logBox = new TextBox
            {
                Height = 165,
                IsReadOnly = true,
                TextWrapping = TextWrapping.Wrap,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Background = new SolidColorBrush(Color.FromRgb(6, 10, 18)),
                Foreground = new SolidColorBrush(Color.FromRgb(203, 213, 225)),
                BorderBrush = new SolidColorBrush(Color.FromRgb(30, 46, 74)),
                Padding = new Thickness(10),
                FontSize = 11.5,
                FlowDirection = FlowDirection.RightToLeft
            };
            diagStack.Children.Add(_logBox);
            _diagPanel.Child = diagStack;
            cardStack.Children.Add(_diagPanel);

            // Collapsible Panel 3: Steam VR Direct Launch + Custom Non-Steam VR Games Library
            _gamesPanel = new Border
            {
                Visibility = Visibility.Collapsed,
                Background = new SolidColorBrush(Color.FromRgb(9, 15, 27)),
                BorderBrush = new SolidColorBrush(Color.FromRgb(30, 46, 74)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(12),
                Padding = new Thickness(16),
                Margin = new Thickness(0, 12, 0, 0)
            };
            var gamesStack = new StackPanel();

            // Section A: Installed Steam VR Games (Direct /VR launch — bypasses ShowLaunchOption modal!)
            var steamGamesHeader = new Grid { Margin = new Thickness(0, 0, 0, 8) };
            steamGamesHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            steamGamesHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            steamGamesHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            steamGamesHeader.Children.Add(new TextBlock
            {
                Text = "🎮 ألعاب Steam VR المثبتة (تشغيل /VR مباشر — يمنع تعليق LAUNCHING / ShowLaunchOption)",
                FontSize = 12,
                FontWeight = FontWeights.Bold,
                Foreground = new SolidColorBrush(Color.FromRgb(56, 189, 248)),
                VerticalAlignment = VerticalAlignment.Center,
                TextWrapping = TextWrapping.Wrap
            });
            var refreshSteamGamesBtn = MakeStyledButton("🔄 تحديث", Color.FromRgb(30, 58, 95), Color.FromRgb(37, 99, 235), 30, 11, () =>
            {
                RefreshSteamVrGamesUi();
                return Task.CompletedTask;
            });
            refreshSteamGamesBtn.Width = 78;
            refreshSteamGamesBtn.Margin = new Thickness(6, 0, 6, 0);
            Grid.SetColumn(refreshSteamGamesBtn, 1);
            steamGamesHeader.Children.Add(refreshSteamGamesBtn);

            var quickRepairSteamBtn = MakeStyledButton("🔄 إصلاح وإنعاش Steam", Color.FromRgb(180, 83, 9), Color.FromRgb(217, 119, 6), 30, 11, () => RepairAndRefreshSteamAsync());
            quickRepairSteamBtn.Width = 152;
            Grid.SetColumn(quickRepairSteamBtn, 2);
            steamGamesHeader.Children.Add(quickRepairSteamBtn);
            gamesStack.Children.Add(steamGamesHeader);

            _steamGamesListPanel = new StackPanel { Margin = new Thickness(0, 0, 0, 12) };
            gamesStack.Children.Add(_steamGamesListPanel);

            gamesStack.Children.Add(new Border
            {
                Height = 1,
                Background = new SolidColorBrush(Color.FromRgb(30, 46, 74)),
                Margin = new Thickness(0, 0, 0, 10)
            });

            // Section B: Custom Non-Steam VR Games (.exe)
            gamesStack.Children.Add(new TextBlock
            {
                Text = "أضف أي لعبة VR خارج ستيم (.exe) — تُحفظ هنا وتُزامَن تلقائياً مع مكتبة SteamVR داخل النظارة.",
                FontSize = 11.5,
                Foreground = new SolidColorBrush(Color.FromRgb(148, 163, 184)),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 10)
            });

            var addBar = new Grid { Margin = new Thickness(0, 0, 0, 10) };
            addBar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            addBar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(195) });

            _cmbGameArgs = new ComboBox
            {
                Height = 38,
                Margin = new Thickness(0, 0, 8, 0),
                FontSize = 12,
                VerticalContentAlignment = VerticalAlignment.Center
            };
            _cmbGameArgs.Items.Add("وضع الإطلاق: تلقائي (بدون وسائط)");
            _cmbGameArgs.Items.Add("وضع الإطلاق: SteamVR (-vr)");
            _cmbGameArgs.Items.Add("وضع الإطلاق: OpenXR (-vrmode openxr)");
            _cmbGameArgs.Items.Add("وضع الإطلاق: OpenVR (-vrmode openvr)");
            _cmbGameArgs.SelectedIndex = 0;
            Grid.SetColumn(_cmbGameArgs, 0);
            addBar.Children.Add(_cmbGameArgs);

            var addGameBtn = MakeStyledButton("➕ إضافة لعبة (.exe)", Color.FromRgb(14, 165, 233), Color.FromRgb(56, 189, 248), 38, 12.5, () =>
            {
                AddCustomGameInteractive();
                return Task.CompletedTask;
            });
            Grid.SetColumn(addGameBtn, 1);
            addBar.Children.Add(addGameBtn);
            gamesStack.Children.Add(addBar);

            _gamesListPanel = new StackPanel();
            gamesStack.Children.Add(_gamesListPanel);
            _gamesPanel.Child = gamesStack;
            cardStack.Children.Add(_gamesPanel);
            RefreshSteamVrGamesUi();
            RefreshCustomGamesUi();

            advToggle.MouseLeftButtonUp += (_, _) =>
            {
                bool open = _advPanel.Visibility != Visibility.Visible;
                _advPanel.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
                _advChevron.Text = open ? "⌃" : "⌄";
            };
            gamesToggle.MouseLeftButtonUp += (_, _) =>
            {
                bool open = _gamesPanel.Visibility != Visibility.Visible;
                _gamesPanel.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
                _gamesChevron.Text = open ? "⌃" : "⌄";
                if (open) RefreshSteamVrGamesUi();
            };
            diagToggle.MouseLeftButtonUp += (_, _) =>
            {
                bool open = _diagPanel.Visibility != Visibility.Visible;
                _diagPanel.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
                _diagChevron.Text = open ? "⌃" : "⌄";
            };

            mainCard.Child = cardStack;
            page.Children.Add(mainCard);

            // ─── Footer ───
            var footer = new Grid { Margin = new Thickness(4, 14, 4, 0) };
            footer.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            footer.Children.Add(new TextBlock
            {
                Text = "واجهة مبسطة لإعداد وتشغيل جلسة VR",
                FontSize = 11.5,
                Foreground = new SolidColorBrush(Color.FromRgb(100, 116, 139))
            });

            var footerLeft = new StackPanel { Orientation = Orientation.Horizontal };
            footerLeft.Children.Add(new TextBlock { Text = "السجل محفوظ محلياً  ·  ", FontSize = 11.5, Foreground = new SolidColorBrush(Color.FromRgb(100, 116, 139)) });
            var openLogLink = new TextBlock
            {
                Text = "عرض السجل",
                FontSize = 11.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(Color.FromRgb(203, 213, 225)),
                Cursor = System.Windows.Input.Cursors.Hand
            };
            openLogLink.MouseLeftButtonUp += (_, _) =>
            {
                try { if (File.Exists(_logFile)) Process.Start(new ProcessStartInfo(_logFile) { UseShellExecute = true }); } catch { }
            };
            footerLeft.Children.Add(openLogLink);
            footerLeft.Children.Add(new TextBlock { Text = "  ·  ", FontSize = 11.5, Foreground = new SolidColorBrush(Color.FromRgb(100, 116, 139)) });
            var openNoteLink = new TextBlock
            {
                Text = "نوتة المعطيات",
                FontSize = 11.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(Color.FromRgb(56, 189, 248)),
                Cursor = System.Windows.Input.Cursors.Hand
            };
            openNoteLink.MouseLeftButtonUp += async (_, _) =>
            {
                try
                {
                    string notePath = await WriteLiveConnectionNoteAsync("فتح يدوي من الواجهة");
                    if (File.Exists(notePath)) Process.Start(new ProcessStartInfo(notePath) { UseShellExecute = true });
                }
                catch { }
            };
            footerLeft.Children.Add(openNoteLink);
            Grid.SetColumn(footerLeft, 1);
            footer.Children.Add(footerLeft);
            page.Children.Add(footer);

            scroll.Content = page;
            outerGrid.Children.Add(scroll);
            Content = outerGrid;

            _telemetryClient = new AlvrTelemetryClient(8082);
            _telemetryClient.SnapshotUpdated += OnTelemetrySnapshotUpdated;
            _telemetryClient.ClosedLoopLog += msg => Log(msg);

            SelectMode(false);
            SelectCodec(2);
            SelectQuality(1);
            SelectVisualPreset(0);

            Loaded += async (_, _) =>
            {
                try
                {
                    Log($"📂 مجلد الأداة: {_rootDir}");
                    Log(IsAdmin() ? "🛡️ يعمل كمسؤول." : "ℹ️ يعمل بدون صلاحيات مسؤول (تعطيل WLAN AutoConfig وإيقاف Afterburner المرفوع يحتاج Run as Administrator).");
                    if (!File.Exists(_adbExe)) Log($"⚠️ adb.exe غير موجود: {_adbExe}");
                    if (!File.Exists(_alvrExe)) Log($"⚠️ ALVR Dashboard.exe غير موجود: {_alvrExe}");
                    if (!File.Exists(_alvrApk)) Log($"ℹ️ ملف ALVR APK غير موجود: {_alvrApk}");
                    if (string.IsNullOrEmpty(_steamVrSettings)) Log("⚠️ لم يتم العثور على steamvr.vrsettings.");

                    CheckRadminVpnWarning();
                    CheckForeignAdbConflict();
                    CheckHandshakeErrorsAndNetworkCauses(logIfZero: false);
                    RefreshSessionResolutionHint();

                    await RecoverFromCrashIfNeededAsync();

                    _wasVrServerRunning = IsProcessRunning("vrserver");
                    if (!_wasVrServerRunning && IsAlvrDriverRegistered())
                    {
                        await SetAlvrDriverRegisteredAsync(false, "🛡️ تم إلغاء تسجيل تعريف ALVR أثناء الخمول لمنع تعطل Steam.exe Watchdog.");
                    }
                    if (!IsProcessRunning("steam"))
                    {
                        ResetSteamConfigAttemptingInit(logChanges: true);
                    }

                    RefreshHotspotStatus();
                    await RefreshHeaderDeviceStatusAsync();
                    _telemetryClient.Start();
                    await WriteLiveConnectionNoteAsync("بدء تشغيل VR Link Pro");

                    _statusTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
                    _statusTimer.Tick += async (_, _) =>
                    {
                        try { await RefreshHeaderDeviceStatusAsync(); }
                        catch { }
                    };
                    _statusTimer.Start();

                    _vrExitWatchTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1500) };
                    _vrExitWatchTimer.Tick += async (_, _) =>
                    {
                        try { await CheckVrServerExitTransitionAsync(); }
                        catch { }
                    };
                    _vrExitWatchTimer.Start();
                }
                catch (Exception ex) { Log("❌ خطأ عند التحميل: " + ex.Message); }
            };

            Closing += (_, _) =>
            {
                try { _vrExitWatchTimer?.Stop(); } catch { }
                try { _statusTimer?.Stop(); } catch { }
                try { _telemetryClient?.Dispose(); } catch { }
                CleanupOnExitSync();
            };
        }

        private void OnTelemetrySnapshotUpdated(AlvrTelemetrySnapshot snap)
        {
            if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished) return;
            lock (_telemetryUiLock)
            {
                var now = DateTime.UtcNow;
                bool importantChange = snap.Connected != _lastTelemetryConnected
                    || snap.HasStats != _lastTelemetryHasStats
                    || snap.AutoIdrCount != _lastTelemetryIdrCount;
                if (!importantChange && (now - _lastTelemetryUiUpdate).TotalMilliseconds < 250) return;
                _lastTelemetryUiUpdate = now;
                _lastTelemetryConnected = snap.Connected;
                _lastTelemetryHasStats = snap.HasStats;
                _lastTelemetryIdrCount = snap.AutoIdrCount;
            }

            Dispatcher.BeginInvoke(() =>
            {
                if (!snap.Connected)
                {
                    _telemetryText.Text = "📡 القياس الحي (8082): بانتظار بدء بث ALVR...";
                    _telemetryText.Foreground = new SolidColorBrush(Color.FromRgb(148, 163, 184));
                    _telemetryBar.BorderBrush = new SolidColorBrush(Color.FromRgb(25, 42, 68));
                    return;
                }

                if (!snap.HasStats)
                {
                    _telemetryText.Text = "🟢 متصل بسيرفر ALVR الحي (8082) — بانتظار إطارات البث...";
                    _telemetryText.Foreground = new SolidColorBrush(Color.FromRgb(52, 211, 153));
                    _telemetryBar.BorderBrush = new SolidColorBrush(Color.FromRgb(20, 83, 65));
                    return;
                }

                string batt = snap.BatteryHmd >= 0 ? $" | 🔋 {snap.BatteryHmd}%{(snap.HmdPlugged ? "⚡" : "")}" : "";
                string idr = snap.AutoIdrCount > 0 ? $" | IDR:{snap.AutoIdrCount}" : "";
                _telemetryText.Text =
                    $"📊 حي (8082): {snap.ClientFps:F0} FPS | الكلي {snap.TotalLatencyMs:F1}ms " +
                    $"(تشفير {snap.EncoderMs:F1} / شبكة {snap.NetworkMs:F1} / فك {snap.DecoderMs:F1} / طابور {snap.DecoderQueueMs:F1}) | " +
                    $"{snap.BitrateMbps:F0} Mbps | فقد {snap.PacketsLostPerSec}/ث{batt}{idr}";
                bool warn = snap.PacketsLostPerSec > 0 || snap.TotalLatencyMs > 55.0 || snap.DecoderQueueMs > 35.0;
                _telemetryText.Foreground = new SolidColorBrush(warn ? Color.FromRgb(251, 191, 36) : Color.FromRgb(134, 239, 172));
                _telemetryBar.BorderBrush = new SolidColorBrush(warn ? Color.FromRgb(146, 64, 14) : Color.FromRgb(20, 83, 65));
            });
        }

        private async Task TriggerManualIdrAsync()
        {
            bool ok = await _telemetryClient.SendInsertIdrAsync();
            if (ok)
            {
                Log("⚡ أُرسل طلب InsertIdr يدوي إلى سيرفر ALVR (127.0.0.1:8082).");
                SetStatus("⚡ تم إنعاش إطار البث (IDR) بنجاح");
            }
            else
            {
                Log("⚠️ تعذر إرسال InsertIdr — تأكد أن SteamVR + ALVR يعملان على المنفذ 8082.");
                SetStatus("⚠️ سيرفر ALVR (8082) غير نشط حالياً");
            }
        }

        public readonly record struct HandshakeErrorStats(int Total, int Error10053, int Error10054);

        public readonly record struct SessionResolutionInfo(string RenderText, string EncodeText, double? RenderScale, double? EncodeScale);

        private static readonly Regex Ipv4Regex = new Regex(
            @"\b(?:(?:25[0-5]|2[0-4]\d|1\d\d|[1-9]?\d)\.){3}(?:25[0-5]|2[0-4]\d|1\d\d|[1-9]?\d)\b",
            RegexOptions.Compiled);

        private static readonly Regex Ipv6Regex = new Regex(
            @"(?<![A-Za-z0-9:])(?:(?:[0-9a-fA-F]{1,4}:){7}[0-9a-fA-F]{1,4}|(?:[0-9a-fA-F]{1,4}:){1,7}:(?:[0-9a-fA-F]{1,4}(?::[0-9a-fA-F]{1,4})*)?|::(?:[fF]{4}:(?:\[IP-REDACTED\]|(?:25[0-5]|2[0-4]\d|1\d\d|[1-9]?\d)(?:\.(?:25[0-5]|2[0-4]\d|1\d\d|[1-9]?\d)){3})|(?:[0-9a-fA-F]{1,4}:){0,6}[0-9a-fA-F]{1,4}))(?:%[A-Za-z0-9._-]+)?(?![A-Za-z0-9:])",
            RegexOptions.Compiled);

        private static readonly Regex AdbDeviceSerialRegex = new Regex(
            @"(?<=^|[\s|,])(?:([A-Za-z0-9][A-Za-z0-9._:-]{5,})(?=\t(?:device|unauthorized|offline|recovery|sideload)\b)|((?=[A-Za-z0-9._:-]*\d)[A-Za-z0-9][A-Za-z0-9._:-]{5,})(?=[ \t]+(?:device|unauthorized|offline|recovery|sideload)\b))",
            RegexOptions.Compiled | RegexOptions.Multiline);

        private static readonly Regex AdbForwardSerialRegex = new Regex(
            @"(?<=^|[\s|,])([A-Za-z0-9][A-Za-z0-9._:-]{5,})(?=\s+tcp:\d+\s+tcp:\d+)",
            RegexOptions.Compiled | RegexOptions.Multiline);

        private static readonly Regex AdbQuotedOrFlagSerialRegex = new Regex(
            @"(?<=\bdevice\s+'|\badb\s+-s\s+)(?:[A-Za-z0-9][A-Za-z0-9._:-]{5,})(?='|\s|$)",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        public static string SanitizeSensitiveText(string text)
        {
            if (string.IsNullOrEmpty(text)) return text;
            string s = Ipv4Regex.Replace(text, m => m.Value == "127.0.0.1" ? m.Value : "[IP-REDACTED]");
            s = Ipv6Regex.Replace(s, m => m.Value == "::1" ? m.Value : "[IP-REDACTED]");
            s = AdbDeviceSerialRegex.Replace(s, "[SERIAL-REDACTED]");
            s = AdbForwardSerialRegex.Replace(s, "[SERIAL-REDACTED]");
            s = AdbQuotedOrFlagSerialRegex.Replace(s, "[SERIAL-REDACTED]");
            return s;
        }

        public static bool IsWiredClientAutolaunchEnabled(string sessionPath)
        {
            if (string.IsNullOrWhiteSpace(sessionPath) || !File.Exists(sessionPath)) return false;
            try
            {
                using var fs = new FileStream(sessionPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var sr = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
                var doc = JsonNode.Parse(sr.ReadToEnd(), null, JsonDocOpts)?.AsObject();
                return doc?["session_settings"]?["connection"]?["wired_client_autolaunch"]?.GetValue<bool>() == true;
            }
            catch { return false; }
        }

        public static string SanitizeAdbForwardList(string fwdOutput)
        {
            if (string.IsNullOrWhiteSpace(fwdOutput)) return "غير مفعّل";
            var parts = new List<string>();
            foreach (var raw in fwdOutput.Split('\n'))
            {
                string line = raw.Trim();
                if (string.IsNullOrEmpty(line)) continue;
                var tokens = line.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                if (tokens.Length >= 3)
                    parts.Add($"{tokens[1]} -> {tokens[2]}");
                else
                    parts.Add(SanitizeSensitiveText(line));
            }
            return parts.Count == 0 ? "غير مفعّل" : string.Join(" , ", parts);
        }

        public static SessionResolutionInfo ReadSessionResolutionScales(string sessionPath)
        {
            if (string.IsNullOrWhiteSpace(sessionPath) || !File.Exists(sessionPath))
                return new SessionResolutionInfo("غير متاح", "غير متاح", null, null);
            try
            {
                var doc = JsonNode.Parse(File.ReadAllText(sessionPath), null, JsonDocOpts)?.AsObject();
                var video = doc?["session_settings"]?["video"] as JsonObject;
                if (video == null)
                    return new SessionResolutionInfo("غير متاح", "غير متاح", null, null);

                static (string Text, double? Scale) FormatRes(JsonObject node)
                {
                    if (node == null) return ("غير متاح", null);
                    string variant = node["variant"]?.ToString();
                    if (string.Equals(variant, "Absolute", StringComparison.OrdinalIgnoreCase))
                    {
                        string w = node["Absolute"]?["width"]?.ToString() ?? "؟";
                        return ($"{w}px", null);
                    }
                    if (node["Scale"] != null && double.TryParse(
                            node["Scale"].ToString(),
                            System.Globalization.NumberStyles.Float,
                            System.Globalization.CultureInfo.InvariantCulture,
                            out double val))
                    {
                        return ($"{val:0.##}x", val);
                    }
                    return ("غير متاح", null);
                }

                var (renderText, renderScale) = FormatRes(video["emulated_headset_view_resolution"] as JsonObject);
                var (encodeText, encodeScale) = FormatRes(video["transcoding_view_resolution"] as JsonObject);
                return new SessionResolutionInfo(renderText, encodeText, renderScale, encodeScale);
            }
            catch
            {
                return new SessionResolutionInfo("غير متاح", "غير متاح", null, null);
            }
        }

        private void RefreshSessionResolutionHint()
        {
            if (_qualityHintText == null) return;
            var res = ReadSessionResolutionScales(ResolveAlvrSessionPath());
            string text = $"session.json الفعلي: Render {res.RenderText} / Encode {res.EncodeText}";
            if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished) return;
            if (Dispatcher.CheckAccess()) _qualityHintText.Text = text;
            else Dispatcher.BeginInvoke(() => _qualityHintText.Text = text);
        }

        public static HandshakeErrorStats CountHandshakeErrors(string crashLogPath)
        {
            if (string.IsNullOrWhiteSpace(crashLogPath) || !File.Exists(crashLogPath))
                return new HandshakeErrorStats(0, 0, 0);
            int total = 0, c10053 = 0, c10054 = 0;
            try
            {
                using var fs = new FileStream(crashLogPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var sr = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
                string line;
                while ((line = sr.ReadLine()) != null)
                {
                    bool has10053 = line.Contains("os error 10053", StringComparison.OrdinalIgnoreCase);
                    bool has10054 = line.Contains("os error 10054", StringComparison.OrdinalIgnoreCase);
                    if (has10053) c10053++;
                    if (has10054) c10054++;
                    if (has10053 || has10054) total++;
                }
            }
            catch { }
            return new HandshakeErrorStats(total, c10053, c10054);
        }

        private static List<string> DetectActiveNetworkAdapters()
        {
            var active = new List<string>();
            try
            {
                foreach (var n in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (n.OperationalStatus != OperationalStatus.Up) continue;
                    if (n.NetworkInterfaceType == NetworkInterfaceType.Loopback ||
                        n.NetworkInterfaceType == NetworkInterfaceType.Tunnel) continue;
                    bool hasIpv4 = n.GetIPProperties().UnicastAddresses
                        .Any(a => a.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork);
                    if (!hasIpv4) continue;
                    if (!string.IsNullOrWhiteSpace(n.Name))
                        active.Add(n.Name);
                }
            }
            catch { }
            return active;
        }

        private string BuildHandshakeCausesSummary(out List<string> activeAdapters)
        {
            string radmin = DetectActiveRadminVpn();
            string foreignAdb = DetectForeignAdbProcess();
            activeAdapters = DetectActiveNetworkAdapters();
            string radminTxt = string.IsNullOrEmpty(radmin) ? "Radmin VPN: غير نشط" : $"Radmin VPN: نشط ({radmin})";
            string adbTxt = string.IsNullOrEmpty(foreignAdb) ? "SideQuest/ADB خارجي: لا يوجد" : "SideQuest/ADB خارجي: نشط";
            string nicTxt = activeAdapters.Count > 1
                ? $"كروت الشبكة النشطة: {activeAdapters.Count} (تعدد كروت: {string.Join(" / ", activeAdapters)})"
                : $"كروت الشبكة النشطة: {activeAdapters.Count}";
            return $"{radminTxt} | {adbTxt} | {nicTxt}";
        }

        private void CheckHandshakeErrorsAndNetworkCauses(bool logIfZero)
        {
            string crashPath = Path.Combine(_alvrDir, "crash_log.txt");
            var hs = CountHandshakeErrors(crashPath);
            if (hs.Total > 0)
            {
                string causes = BuildHandshakeCausesSummary(out _);
                Log($"⚠️ عدّاد أخطاء Handshake في crash_log.txt: الإجمالي={hs.Total} (os error 10053: {hs.Error10053} | os error 10054: {hs.Error10054}) — فحص الأسباب المحتملة: {causes}");
            }
            else if (logIfZero)
            {
                Log("✅ عدّاد أخطاء Handshake في crash_log.txt: 0 (10053=0 | 10054=0).");
            }
        }

        private string DetectActiveRadminVpn()
        {
            try
            {
                var radmin = NetworkInterface.GetAllNetworkInterfaces()
                    .FirstOrDefault(n => n.OperationalStatus == OperationalStatus.Up
                        && ((n.Name ?? "").Contains("Radmin", StringComparison.OrdinalIgnoreCase)
                            || (n.Description ?? "").Contains("Radmin", StringComparison.OrdinalIgnoreCase)));
                if (radmin != null)
                {
                    // لا نكتب عنوان VPN/IP أبداً في السجل أو التقرير
                    return radmin.Name;
                }
            }
            catch { }
            return null;
        }

        private void CheckRadminVpnWarning()
        {
            string radmin = DetectActiveRadminVpn();
            if (!string.IsNullOrEmpty(radmin))
                Log($"⚠️ تنبيه شبكة: محوّل Radmin VPN نشط ({radmin}) — قد يربك اكتشاف الشبكة المحلية في وضع Wi-Fi. يُفضّل تعطيله مؤقتاً أثناء اللعب.");
        }

        private string DetectForeignAdbProcess()
        {
            try
            {
                string expectedFull = File.Exists(_adbExe) ? Path.GetFullPath(_adbExe) : null;
                foreach (var p in Process.GetProcessesByName("adb"))
                {
                    try
                    {
                        string path = p.MainModule?.FileName;
                        if (string.IsNullOrEmpty(path)) continue;
                        if (expectedFull == null || !string.Equals(Path.GetFullPath(path), expectedFull, StringComparison.OrdinalIgnoreCase))
                            return $"{path} (PID {p.Id})";
                    }
                    catch { }
                    finally { p.Dispose(); }
                }
            }
            catch { }
            return null;
        }

        private void CheckForeignAdbConflict()
        {
            string foreign = DetectForeignAdbProcess();
            if (!string.IsNullOrEmpty(foreign))
                Log($"⚠️ تعارض ADB مكتشف: تعمل نسخة adb.exe خارجية ({foreign}) مثل SideQuest — قد تتعارض مع منفذ 5037. أغلق SideQuest أو اترك VR Link Pro يوحّد ADB عند بدء USB.");
        }

        private bool _isRefreshingStatus;

        private static bool IsAlvrPortOpen()
        {
            try
            {
                var props = IPGlobalProperties.GetIPGlobalProperties();
                if (props.GetActiveUdpListeners().Any(ep => ep.Port == 9943 || ep.Port == 9944)) return true;
                if (props.GetActiveTcpListeners().Any(ep => ep.Port == 9943 || ep.Port == 9944)) return true;
            }
            catch { }
            return false;
        }

        private string GetStreamingClientName()
        {
            try
            {
                string sPath = ResolveAlvrSessionPath();
                if (string.IsNullOrEmpty(sPath) || !File.Exists(sPath)) return null;
                var doc = JsonNode.Parse(File.ReadAllText(sPath), null, JsonDocOpts)?.AsObject();
                if (doc?["client_connections"] is JsonObject cc)
                {
                    foreach (var kv in cc)
                    {
                        if (kv.Value is JsonObject c && c["connection_state"]?.ToString() == "Streaming")
                            return c["display_name"]?.ToString() ?? kv.Key;
                    }
                }
            }
            catch { }
            return null;
        }

        private async Task<bool> WaitForAlvrPortAsync(int maxMs = 9000)
        {
            int waited = 0;
            while (waited < maxMs)
            {
                if (IsAlvrPortOpen()) return true;
                await Task.Delay(500);
                waited += 500;
            }
            return IsAlvrPortOpen();
        }

        private async Task RefreshHeaderDeviceStatusAsync()
        {
            if (_isRefreshingStatus) return;
            _isRefreshingStatus = true;
            try
            {
                var usbSpeedTask = Task.Run(() => UsbSpeedDetector.DetectQuestUsbSpeed());
                bool connected = false;
                string battInfo = "";
                if (File.Exists(_adbExe))
                {
                    var (code, outTxt) = await RunProcessAsync(_adbExe, "devices", 5000);
                    connected = code == 0 && (outTxt ?? "").Contains("\tdevice");
                    if (connected)
                    {
                        var (bCode, bOut) = await RunProcessAsync(_adbExe, "shell dumpsys battery", 5000);
                        if (bCode == 0)
                        {
                            var m = Regex.Match(bOut ?? "", @"level:\s*(\d+)");
                            if (m.Success) battInfo = $" • البطارية {m.Groups[1].Value}%";
                        }
                    }
                }
                _lastUsbSpeed = await usbSpeedTask;
                bool portOpen = IsAlvrPortOpen();
                string streamingName = GetStreamingClientName();
                if (!IsProcessRunning("steam"))
                {
                    ResetSteamConfigAttemptingInit(logChanges: true);
                }
                string showLaunchWarn = DetectUnresolvedShowLaunchOption();
                if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished) return;
                Dispatcher.Invoke(() =>
                {
                    UpdatePresetLabels();

                    bool hadShowLaunchWarn = !string.IsNullOrEmpty(_lastShowLaunchWarning);
                    if (!string.IsNullOrEmpty(showLaunchWarn))
                    {
                        if (!_isBusyOperation)
                        {
                            _statusBadge.Text = $"⚠️ نافذة ShowLaunchOption معلّقة في Steam ({showLaunchWarn}) — اضغط '🔄 إصلاح وإنعاش Steam' ثم شغّل عبر '▶ تشغيل VR مباشر'";
                            _statusBadge.Foreground = new SolidColorBrush(Color.FromRgb(251, 191, 36));
                        }
                        if (_lastShowLaunchWarning != showLaunchWarn)
                        {
                            _lastShowLaunchWarning = showLaunchWarn;
                            Log($"⚠️ تم رصد تعليق ShowLaunchOption في console_log.txt ({showLaunchWarn}) — اضغط '🔄 إصلاح وإنعاش Steam' لفك التعليق، ثم شغّل اللعبة من '🎮 مكتبة ألعابي' عبر '▶ تشغيل VR مباشر'.");
                        }
                    }
                    else
                    {
                        _lastShowLaunchWarning = null;
                        if (hadShowLaunchWarn && !_isBusyOperation)
                        {
                            _statusBadge.Text = "✅ لا توجد نافذة ShowLaunchOption معلّقة — جاهز للتشغيل";
                            _statusBadge.Foreground = new SolidColorBrush(Color.FromRgb(148, 163, 184));
                        }
                    }

                    if (_lastUsbSpeed.Found && _lastUsbSpeed.IsUsb2OrSlower)
                    {
                        _usbSpeedBanner.Text = $"⚠️ سرعة المنفذ/الكيبل: {_lastUsbSpeed.SpeedLabelAr} — تم تثبيت سقف USB عند 180 Mbps لمنع التقطيع (بدّل الكيبل/المنفذ إلى USB 3.x للوصول إلى 300 Mbps)";
                        _usbSpeedBanner.Foreground = new SolidColorBrush(Color.FromRgb(251, 191, 36));
                        _usbSpeedBanner.Visibility = Visibility.Visible;
                    }
                    else if (_lastUsbSpeed.Found && _lastUsbSpeed.IsUsb3OrFaster)
                    {
                        _usbSpeedBanner.Text = $"✅ سرعة المنفذ/الكيبل: {_lastUsbSpeed.SpeedLabelAr} — جاهز حتى 300 Mbps";
                        _usbSpeedBanner.Foreground = new SolidColorBrush(Color.FromRgb(52, 211, 153));
                        _usbSpeedBanner.Visibility = Visibility.Visible;
                    }
                    else
                    {
                        _usbSpeedBanner.Visibility = Visibility.Collapsed;
                    }

                    if (!string.IsNullOrEmpty(streamingName))
                    {
                        _deviceSubText.Text = $"{streamingName} يبث الآن عبر ALVR{battInfo}";
                        _connStateText.Text = "متصل ويبث الآن";
                        _connStateText.Foreground = new SolidColorBrush(Color.FromRgb(52, 211, 153));
                        _headerPillText.Text = "●  النظارة متصلة وتبث";
                    }
                    else
                    {
                        _deviceSubText.Text = connected ? $"متصل بالكمبيوتر (USB){battInfo}" : "جاهز للاتصال اللاسلكي (Wi-Fi 6 LAN) أو اشبك الكيبل";
                        _connStateText.Text = portOpen ? "السيرفر مفتوح (9943)" : (connected ? "مستقر" : "جاهز للربط");
                        _connStateText.Foreground = new SolidColorBrush((connected || portOpen) ? Color.FromRgb(52, 211, 153) : Color.FromRgb(56, 189, 248));
                        _headerPillText.Text = portOpen ? "●  سيرفر ALVR جاهز" : (connected ? "●  جاهز للاتصال" : "●  وضع لاسلكي متاح");
                    }
                });
            }
            catch { }
            finally { _isRefreshingStatus = false; }
        }

        private async Task StopExistingVrSessionsAsync()
        {
            bool prevSuppress = _suppressAutoUnregister;
            _suppressAutoUnregister = true;
            try
            {
                string[] steamVrNames = { "vrmonitor", "vrserver", "vrcompositor" };
                bool steamVrRunning = steamVrNames.Any(IsProcessRunning);
                bool alvrRunning = IsProcessRunning("ALVR Dashboard");

                if (!steamVrRunning && !alvrRunning)
                {
                    if (IsAlvrDriverRegistered())
                    {
                        await SetAlvrDriverRegisteredAsync(false, "🛡️ إلغاء تسجيل تعريف ALVR في وضع الخمول لمنع تعطل Steam.exe Watchdog.");
                    }
                    _wasVrServerRunning = false;
                    return;
                }

                SetStatus("⏳ جاري إغلاق SteamVR أولاً بلطف ثم عزل تعريف ALVR...");
                Log("🔄 إغلاق لطيف لـ SteamVR (vrmonitor أولاً قبل ALVR Dashboard) لمنع Safe Mode وتعطل Steam.exe...");

                // 1) إغلاق vrmonitor أولاً وانتظار خروج vrserver و vrcompositor بالكامل قبل إغلاق ALVR Dashboard
                if (steamVrRunning)
                {
                    bool vrmonitorFound = false;
                    foreach (var p in Process.GetProcessesByName("vrmonitor"))
                    {
                        vrmonitorFound = true;
                        try { p.CloseMainWindow(); } catch { }
                        finally { p.Dispose(); }
                    }

                    bool steamVrStopped = false;
                    int maxWaitSteps = vrmonitorFound ? 18 : 4;
                    for (int i = 0; i < maxWaitSteps; i++)
                    {
                        await Task.Delay(250);
                        if (!steamVrNames.Any(IsProcessRunning))
                        {
                            steamVrStopped = true;
                            break;
                        }
                    }

                    if (!steamVrStopped)
                    {
                        Log(vrmonitorFound
                            ? "⚠️ بعض عمليات SteamVR ما زالت عالقة بعد 4.5 ثوانٍ — إغلاق احتياطي لـ SteamVR..."
                            : "⚠️ عمليات vrserver/vrcompositor عالقة بدون vrmonitor — إغلاق احتياطي لـ SteamVR...");
                        foreach (var n in steamVrNames)
                        {
                            foreach (var p in Process.GetProcessesByName(n))
                            {
                                try { p.Kill(); } catch { }
                                finally { p.Dispose(); }
                            }
                        }
                        for (int i = 0; i < 12; i++)
                        {
                            await Task.Delay(250);
                            if (!steamVrNames.Any(IsProcessRunning)) break;
                        }
                    }
                    else
                    {
                        Log("✅ أُغلق SteamVR (vrmonitor / vrserver / vrcompositor) بسلام.");
                    }
                }

                // 2) فور خروج vrserver مباشرة: إلغاء تسجيل تعريف ALVR قبل مرور 6 ثوانٍ على SteamWatchdog!
                _wasVrServerRunning = false;
                if (!IsProcessRunning("vrserver") && IsAlvrDriverRegistered())
                {
                    await SetAlvrDriverRegisteredAsync(false, "🛡️ أُلغي تسجيل تعريف ALVR فور خروج vrserver (يمنع تعطل Steam.exe Watchdog بعد 6 ثوانٍ).");
                }

                // 3) الآن إغلاق ALVR Dashboard بلطف
                if (IsProcessRunning("ALVR Dashboard"))
                {
                    foreach (var p in Process.GetProcessesByName("ALVR Dashboard"))
                    {
                        try { p.CloseMainWindow(); } catch { }
                        finally { p.Dispose(); }
                    }
                    for (int i = 0; i < 10; i++)
                    {
                        await Task.Delay(250);
                        if (!IsProcessRunning("ALVR Dashboard"))
                        {
                            Log("✅ أُغلق ALVR Dashboard بسلام.");
                            return;
                        }
                    }
                    Log("⚠️ ALVR Dashboard ما زال عالقاً — إغلاق احتياطي...");
                    foreach (var p in Process.GetProcessesByName("ALVR Dashboard"))
                    {
                        try { p.Kill(); } catch { }
                        finally { p.Dispose(); }
                    }
                    for (int i = 0; i < 8; i++)
                    {
                        await Task.Delay(250);
                        if (!IsProcessRunning("ALVR Dashboard")) break;
                    }
                }
            }
            finally
            {
                _suppressAutoUnregister = prevSuppress;
            }
        }

        private void ClearSteamVrSafeModeFlags()
        {
            if (string.IsNullOrEmpty(_steamVrSettings) || !File.Exists(_steamVrSettings)) return;
            if (IsProcessRunning("vrserver") || IsProcessRunning("vrmonitor")) return;
            try
            {
                var root = JsonNode.Parse(File.ReadAllText(_steamVrSettings), null, JsonDocOpts)?.AsObject();
                if (root == null) return;
                bool changed = false;

                foreach (var drvKey in new[] { "driver_alvr_server", "driver_vrlink" })
                {
                    if (root[drvKey] is JsonObject drv && drv["blocked_by_safe_mode"]?.GetValue<bool>() == true)
                    {
                        drv["blocked_by_safe_mode"] = false;
                        changed = true;
                        Log($"🛡️ أُزيل حظر Safe Mode عن تعريف ({drvKey}).");
                    }
                }
                if (changed)
                    File.WriteAllText(_steamVrSettings, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
            }
            catch (Exception ex) { Log("⚠️ تعذر فحص Safe Mode في steamvr.vrsettings: " + ex.Message); }
        }

        private static string FindVrPathRegExe()
        {
            string[] vrPathRegCandidates =
            {
                @"C:\Program Files (x86)\Steam\steamapps\common\SteamVR\bin\win64\vrpathreg.exe",
                @"D:\SteamLibrary\steamapps\common\SteamVR\bin\win64\vrpathreg.exe"
            };
            return vrPathRegCandidates.FirstOrDefault(File.Exists);
        }

        public static string NormalizeDriverPath(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return "";
            try
            {
                return Path.GetFullPath(path.Trim().Replace('/', '\\')).TrimEnd('\\');
            }
            catch
            {
                return path.Trim().Replace('/', '\\').TrimEnd('\\');
            }
        }

        public static bool TryCheckDriverRegisteredInVrPathFile(string openVrPathsFile, string targetDriverDir, out bool isRegistered, out string error)
        {
            isRegistered = false;
            error = null;
            if (string.IsNullOrWhiteSpace(openVrPathsFile) || !File.Exists(openVrPathsFile))
            {
                error = "ملف openvrpaths.vrpath غير موجود";
                return false;
            }
            string expected = NormalizeDriverPath(targetDriverDir);
            if (string.IsNullOrEmpty(expected))
            {
                error = "مسار تعريف ALVR غير صالح";
                return false;
            }
            try
            {
                using var fs = new FileStream(openVrPathsFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var sr = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
                var root = JsonNode.Parse(sr.ReadToEnd(), null, JsonDocOpts)?.AsObject();
                if (root == null)
                {
                    error = "تعذر تحليل JSON لملف openvrpaths.vrpath";
                    return false;
                }
                if (root["external_drivers"] is JsonArray drivers)
                {
                    foreach (var item in drivers)
                    {
                        string entry = item?.GetValue<string>();
                        if (!string.IsNullOrEmpty(entry) &&
                            string.Equals(NormalizeDriverPath(entry), expected, StringComparison.OrdinalIgnoreCase))
                        {
                            isRegistered = true;
                            return true;
                        }
                    }
                }
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }

        public static bool IsDriverRegisteredInVrPathFile(string openVrPathsFile, string targetDriverDir)
            => TryCheckDriverRegisteredInVrPathFile(openVrPathsFile, targetDriverDir, out bool isReg, out _) && isReg;

        private static string GetOpenVrPathsFilePath()
            => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "openvr", "openvrpaths.vrpath");

        private bool IsAlvrDriverRegistered()
            => IsDriverRegisteredInVrPathFile(GetOpenVrPathsFilePath(), _alvrDir);

        private void UnregisterAlvrDriverSync()
        {
            try
            {
                if (IsProcessRunning("vrserver")) return;
                if (!IsAlvrDriverRegistered()) return;
                string vrPathReg = FindVrPathRegExe();
                if (string.IsNullOrEmpty(vrPathReg)) return;
                int code = RunProcessSyncWithExitCode(vrPathReg, $"removedriver \"{_alvrDir}\"");
                bool readOk = TryCheckDriverRegisteredInVrPathFile(GetOpenVrPathsFilePath(), _alvrDir, out bool stillRegistered, out string readErr);
                if (code != 0 || !readOk || stillRegistered)
                {
                    string errDetail = readOk ? $"ما زال مسجلاً={(stillRegistered ? "نعم" : "لا")}" : $"تعذر التحقق من openvrpaths.vrpath: {readErr}";
                    Log($"⚠️ فشل التحقق من إلغاء تسجيل تعريف ALVR عند الإغلاق (vrpathreg exit={code}, {errDetail}).");
                }
            }
            catch { }
        }

        private async Task CheckVrServerExitTransitionAsync()
        {
            if (System.Threading.Interlocked.Exchange(ref _vrExitWatchBusy, 1) != 0) return;
            try
            {
                bool vrNowRunning = IsProcessRunning("vrserver");
                if (_wasVrServerRunning && !vrNowRunning)
                {
                    _wasVrServerRunning = false;
                    if (!_suppressAutoUnregister && IsAlvrDriverRegistered())
                    {
                        await SetAlvrDriverRegisteredAsync(false, "🛡️ رُصد خروج vrserver — أُلغي تسجيل تعريف ALVR وتأكدت إزالته من openvrpaths.vrpath.");
                    }
                    if (!IsProcessRunning("steam"))
                    {
                        ResetSteamConfigAttemptingInit(logChanges: true);
                    }
                }
                else
                {
                    _wasVrServerRunning = vrNowRunning;
                }
            }
            catch { }
            finally
            {
                System.Threading.Interlocked.Exchange(ref _vrExitWatchBusy, 0);
            }
        }

        private async Task<bool> SetAlvrDriverRegisteredAsync(bool register, string customLog = null)
        {
            string vrPathReg = FindVrPathRegExe();
            if (string.IsNullOrEmpty(vrPathReg))
            {
                Log("❌ تعذر العثور على vrpathreg.exe — لم يُعدَّل تسجيل تعريف ALVR.");
                return false;
            }

            await _driverRegLock.WaitAsync();
            try
            {
                string ovp = GetOpenVrPathsFilePath();
                if (!register && TryCheckDriverRegisteredInVrPathFile(ovp, _alvrDir, out bool alreadyReg, out _) && !alreadyReg)
                    return true;

                try
                {
                    string ovpBak = ovp + ".vrlink.bak";
                    if (File.Exists(ovp) && !File.Exists(ovpBak))
                        File.Copy(ovp, ovpBak, false);
                }
                catch { }

                string action = register ? "adddriver" : "removedriver";
                string cmd = $"{action} \"{_alvrDir}\"";
                var (code, outTxt) = await RunProcessAsync(vrPathReg, cmd, 8000);
                bool readOk = TryCheckDriverRegisteredInVrPathFile(ovp, _alvrDir, out bool isNowRegistered, out string readErr);
                bool verified = (code == 0) && readOk && (isNowRegistered == register);

                if (!verified)
                {
                    string detail = string.IsNullOrWhiteSpace(outTxt) ? "" : $" | {outTxt.Trim()}";
                    string stateInfo = readOk
                        ? $"المسار مسجّل فعلياً في openvrpaths.vrpath={(isNowRegistered ? "نعم" : "لا")}"
                        : $"تعذر قراءة openvrpaths.vrpath للتحقق ({readErr})";
                    Log($"❌ فشل التحقق من vrpathreg ({action}): exit={code} | {stateInfo}{detail}");
                    return false;
                }

                if (!string.IsNullOrEmpty(customLog))
                {
                    Log(customLog);
                }
                else
                {
                    Log(register
                        ? "🔌 تم تفعيل تعريف ALVR داخل SteamVR والتحقق من المسار في openvrpaths.vrpath."
                        : "📡 أُلغي تسجيل تعريف ALVR وتم التحقق من إزالة المسار من openvrpaths.vrpath.");
                }
                return true;
            }
            finally
            {
                _driverRegLock.Release();
            }
        }

        private static string GetOpenXrActiveRuntime()
        {
            try
            {
                using var k = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Khronos\OpenXR\1");
                return k?.GetValue("ActiveRuntime") as string;
            }
            catch { return null; }
        }

        private async Task EnsureFirewallRulesAsync()
        {
            if (!IsAdmin())
            {
                SetStatus("⚠️ يتطلب صلاحية مسؤول");
                Log("⚠️ [الجدار الناري]: إضافة قواعد منافذ ALVR (9943/9944) تتطلب تشغيل VR Link Pro كمسؤول (Run as Administrator).");
                return;
            }
            SetStatus("⏳ جاري إضافة قواعد الجدار الناري لمنافذ ALVR (9943/9944)...");
            await RunProcessAsync("netsh.exe", "advfirewall firewall delete rule name=\"VRLinkPro ALVR UDP\"");
            await RunProcessAsync("netsh.exe", "advfirewall firewall delete rule name=\"VRLinkPro ALVR TCP\"");
            var r1 = await RunProcessAsync("netsh.exe", "advfirewall firewall add rule name=\"VRLinkPro ALVR UDP\" dir=in action=allow protocol=UDP localport=9943-9944");
            var r2 = await RunProcessAsync("netsh.exe", "advfirewall firewall add rule name=\"VRLinkPro ALVR TCP\" dir=in action=allow protocol=TCP localport=9943-9944");
            if (r1.Code == 0 && r2.Code == 0)
            {
                SetStatus("✅ فُتحت منافذ ALVR (9943/9944) في الجدار الناري");
                Log("🛡️ أُضيفت قواعد الجدار الناري لمنافذ ALVR (UDP/TCP 9943-9944) بنجاح.");
            }
            else
            {
                SetStatus("❌ فشل تعديل الجدار الناري");
                Log($"❌ [Firewall]: {r1.Output} {r2.Output}");
            }
        }

        private PresetSpec GetPresetSpec(int idx)
        {
            idx = Math.Clamp(idx, 0, 2);
            int codecIdx = Math.Clamp(_codecIdx, 0, 2);
            string name = idx == 0 ? "متوازن" : idx == 1 ? "سريع" : "أقصى جودة";
            double renderScale = idx == 0 ? 1.30 : 1.35;
            double encodeScale = idx == 0 ? 1.12 : idx == 1 ? 1.15 : 1.20;
            int encodeWidth = idx == 0 ? 2304 : idx == 1 ? 2688 : 3072;
            int streamFormatWidth = idx == 0 ? 1152 : idx == 1 ? 1344 : 1536;
            double sharp = Math.Round(Math.Clamp(_liveSharpening, 0.0, 1.0), 2);

            string codecVariant = codecIdx == 0 ? "AV1" : codecIdx == 1 ? "H264" : "Hevc";
            string codecLabel = codecIdx == 0 ? "AV1 8-bit Safe" : codecIdx == 1 ? "H.264+ Razor" : "HEVC 10-bit Balanced";
            // AV1 + 10-bit + FullResolution multi-pass causes NVENC handshake abort (os error 10053) on ALVR v20.14.1 + Quest 3S.
            // Keep HEVC on 10-bit P5/FullResolution, H.264+ on 8-bit P5/FullResolution, and AV1 on 8-bit P4/Disabled multi-pass.
            bool use10Bit = codecIdx == 2;
            string nvencPreset = codecIdx == 0 ? "P4" : "P5";
            string nvencMultiPass = codecIdx == 0 ? "Disabled" : "FullResolution";
            int nvencPresetId = codecIdx == 0 ? 4 : 5;
            int nvencMultiPassId = codecIdx == 0 ? 0 : 2;

            int bitrate;
            bool clampedForUsb2 = false;
            if (_useUsb)
            {
                if (_lastUsbSpeed.IsUsb3OrFaster)
                {
                    bitrate = codecIdx switch
                    {
                        0 => idx == 0 ? 140 : idx == 1 ? 160 : 180, // AV1 8-bit Safe USB 3.x
                        1 => idx == 0 ? 380 : idx == 1 ? 450 : 500, // H.264+ Razor USB 3.x (up to 500 Mbps)
                        _ => idx == 0 ? 150 : idx == 1 ? 220 : 300  // HEVC 10-bit USB 3.x
                    };
                }
                else
                {
                    bitrate = codecIdx switch
                    {
                        1 => idx == 0 ? 140 : idx == 1 ? 160 : 180,
                        _ => idx == 0 ? 110 : idx == 1 ? 150 : 180
                    };
                    clampedForUsb2 = _lastUsbSpeed.IsUsb2OrSlower && (codecIdx == 1 || idx == 2);
                }
            }
            else
            {
                bitrate = codecIdx switch
                {
                    0 => idx == 0 ? 120 : idx == 1 ? 150 : 180, // AV1 8-bit Safe (120-180 Mbps CBR)
                    1 => idx == 0 ? 380 : idx == 1 ? 420 : 450, // H.264+ Razor (380-450 Mbps CBR)
                    _ => idx == 0 ? 120 : idx == 1 ? 150 : 180  // HEVC 10-bit Balanced (150-180 Mbps CBR golden zone)
                };
            }

            return new PresetSpec(name, codecVariant, codecLabel, use10Bit, bitrate, renderScale, encodeScale, encodeWidth, streamFormatWidth, sharp, clampedForUsb2, nvencPreset, nvencMultiPass, nvencPresetId, nvencMultiPassId);
        }

        private void UpdatePresetLabels()
        {
            if (_segBalancedSub == null || _segFastSub == null || _segMaxSub == null) return;
            var p0 = GetPresetSpec(0);
            var p1 = GetPresetSpec(1);
            var p2 = GetPresetSpec(2);
            string modeTag = (!_useUsb && _chkAdaptiveBitrate?.IsChecked == true) ? "Adap" : "CBR";
            _segBalancedSub.Text = $"{p0.BitrateMbps}M {modeTag}";
            _segFastSub.Text = $"{p1.BitrateMbps}M {modeTag}";
            _segMaxSub.Text = p2.ClampedForUsb2 ? $"{p2.BitrateMbps}M (USB2)" : $"{p2.BitrateMbps}M {modeTag}";

            if (_segCodecAv1Sub != null && _segCodecH264Sub != null && _segCodecHevcSub != null)
            {
                _segCodecAv1Sub.Text = _useUsb && _lastUsbSpeed.IsUsb3OrFaster ? "180M" : "150M CBR";
                _segCodecH264Sub.Text = _useUsb
                    ? (_lastUsbSpeed.IsUsb3OrFaster ? "500M" : "180M USB2")
                    : "420M CBR";
                _segCodecHevcSub.Text = _useUsb && _lastUsbSpeed.IsUsb3OrFaster ? "220M" : "150M CBR";
            }

            if (_sldBitrate != null && _txtBitrateVal != null)
            {
                var cur = GetPresetSpec(_qualityIdx);
                _syncingSliders = true;
                _sldBitrate.Value = Math.Clamp(cur.BitrateMbps, (int)_sldBitrate.Minimum, (int)_sldBitrate.Maximum);
                _txtBitrateVal.Text = $"{cur.BitrateMbps}M";
                _syncingSliders = false;
            }
            RefreshSessionResolutionHint();
        }

        private void SelectCodec(int idx)
        {
            _codecIdx = Math.Clamp(idx, 0, 2);
            StyleSegment(_segCodecAv1, _codecIdx == 0);
            StyleSegment(_segCodecH264, _codecIdx == 1);
            StyleSegment(_segCodecHevc, _codecIdx == 2);
            UpdatePresetLabels();
        }

        private void SelectVisualPreset(int idx)
        {
            _visualPresetIdx = Math.Clamp(idx, 0, 3);
            StyleSegment(_visPresetCrystal, _visualPresetIdx == 0);
            StyleSegment(_visPresetDesktop, _visualPresetIdx == 1);
            StyleSegment(_visPresetCinema, _visualPresetIdx == 2);
            StyleSegment(_visPresetComp, _visualPresetIdx == 3);

            switch (_visualPresetIdx)
            {
                case 0: // Crystal Sharp (Default — Anti-Shimmer calibrated)
                    _liveSharpening = 0.12;
                    _liveContrast = 0.03;
                    _liveBrightness = 0.0;
                    _liveGamma = 1.02;
                    _liveSaturation = 0.54;
                    break;
                case 1: // Desktop / Screen Share Ultra (Crisp text + anti-shimmer neutral desktop colors)
                    _liveSharpening = 0.18;
                    _liveContrast = 0.03;
                    _liveBrightness = 0.0;
                    _liveGamma = 1.00;
                    _liveSaturation = 0.50;
                    break;
                case 2: // Cinema Rich
                    _liveSharpening = 0.08;
                    _liveContrast = 0.06;
                    _liveBrightness = -0.01;
                    _liveGamma = 1.04;
                    _liveSaturation = 0.57;
                    break;
                case 3: // Competitive Low-Latency
                    _liveSharpening = 0.15;
                    _liveContrast = 0.03;
                    _liveBrightness = 0.02;
                    _liveGamma = 1.00;
                    _liveSaturation = 0.52;
                    break;
            }

            if (_sldSharpening != null && _txtSharpeningVal != null)
            {
                _syncingSliders = true;
                _sldSharpening.Value = _liveSharpening;
                _txtSharpeningVal.Text = $"{_liveSharpening:F2}";
                _syncingSliders = false;
            }
        }

        private async Task ActivateDesktopShareModeAsync()
        {
            if (System.Threading.Volatile.Read(ref _lifecycleOpActive) != 0)
            {
                Log("⏳ توجد عملية تشغيل/إصلاح قيد التنفيذ حالياً — انتظر اكتمالها أولاً.");
                return;
            }

            SelectCodec(2);        // HEVC 10-bit Balanced (rock-solid, zero banding on UI/text)
            SelectQuality(2);      // أقصى جودة: Render 1.35x / Encode 1.20x + 180 Mbps CBR
            SelectVisualPreset(1); // Desktop Share Ultra: CAS 0.18, γ=1.00, Contrast 0.03, Sat 0.50
            if (_chkUseSteamLink != null) _chkUseSteamLink.IsChecked = false;
            if (_chkAdaptiveBitrate != null) _chkAdaptiveBitrate.IsChecked = false;
            if (_chkIntraRefresh != null) _chkIntraRefresh.IsChecked = false;
            UpdatePresetLabels();

            var preset = GetPresetSpec(_qualityIdx);
            int targetBitrate = preset.BitrateMbps;
            if (_useUsb && _lastUsbSpeed.IsUsb2OrSlower && targetBitrate > 180)
                targetBitrate = 180;

            var snap = _telemetryClient.GetSnapshot();
            if (snap.Connected)
            {
                bool liveSent = await _telemetryClient.SendLiveVisualSettingsAsync(
                    _liveSharpening,
                    _liveContrast,
                    _liveBrightness,
                    _liveGamma,
                    _liveSaturation,
                    targetBitrate,
                    useAdaptiveBitrate: false,
                    enableColorCorrection: true,
                    disableFoveatedEncoding: true);
                if (liveSent)
                {
                    await _telemetryClient.SendInsertIdrAsync();
                    Log($"🖥️ [وضع الشير الفائق — تطبيق حي 8082] CAS={_liveSharpening:F2} | γ={_liveGamma:F2} | Sat={_liveSaturation:F2} | Foveation=OFF | {targetBitrate}Mbps CBR + InsertIdr فوري (افتح Desktop View داخل SteamVR).");
                    SetStatus($"🖥️ تم تفعيل وضع الشير الفائق حياً ({targetBitrate} Mbps CBR • CAS {_liveSharpening:F2} • صفر تموّج)");
                    return;
                }
            }

            var curRes = ReadSessionResolutionScales(ResolveAlvrSessionPath());
            Log($"🖥️ تفعيل وضع الشير وسطح المكتب الفائق: HEVC 10-bit 180Mbps CBR (session.json الحالي: Render {curRes.RenderText} / Encode {curRes.EncodeText}) + Foveation=OFF + CAS {_liveSharpening:F2} + SteamVR Overlay High...");
            await RunMainLaunchAsync();
        }

        private async Task ApplyLiveCalibrationAsync()
        {
            int targetBitrate = (int)Math.Round(_sldBitrate.Value);
            if (_useUsb && _lastUsbSpeed.IsUsb2OrSlower && targetBitrate > 180)
                targetBitrate = 180;

            bool useAdaptive = !_useUsb && _chkAdaptiveBitrate.IsChecked == true;
            bool liveSent = await _telemetryClient.SendLiveVisualSettingsAsync(
                _liveSharpening,
                _liveContrast,
                _liveBrightness,
                _liveGamma,
                _liveSaturation,
                targetBitrate,
                useAdaptive,
                enableColorCorrection: true);

            if (liveSent)
            {
                Log($"🎨 [معايرة حية 8082] طُبّقت فوراً: CAS={_liveSharpening:F2} | Contrast={_liveContrast:F2} | Gamma={_liveGamma:F2} | Sat={_liveSaturation:F2} | Bitrate={targetBitrate}Mbps ({(useAdaptive ? "Adaptive" : "CBR")}).");
                SetStatus($"🎨 طُبّقت المعايرة البصرية الحية فوراً (CAS {_liveSharpening:F2} / {targetBitrate} Mbps)");
                return;
            }

            // Fallback when ALVR server is offline: persist directly into session.json if Dashboard isn't running
            if (!IsProcessRunning("ALVR Dashboard"))
            {
                var preset = GetPresetSpec(_qualityIdx) with { BitrateMbps = targetBitrate };
                bool saved = ApplyAlvr(preset, _useUsb);
                if (saved)
                {
                    RefreshSessionResolutionHint();
                    if (!IsProcessRunning("vrserver") && !IsProcessRunning("vrmonitor") && !IsProcessRunning("vrcompositor"))
                        ApplySteamLink(preset.EncodeWidth, preset.StreamFormatWidth, preset.BitrateMbps, preset.Sharp);
                    Log($"🎨 [معايرة محفوظة] السيرفر متوقف حالياً — حُفظت المعايرة مباشرة في session.json (CAS={_liveSharpening:F2} | Gamma={_liveGamma:F2} | Bitrate={targetBitrate}Mbps).");
                    SetStatus($"💾 حُفظت المعايرة البصرية في session.json (CAS {_liveSharpening:F2} / {targetBitrate} Mbps)");
                    return;
                }
            }

            Log("⚠️ تعذر تطبيق المعايرة الحية — تأكد أن ALVR يعمل على المنفذ 8082 أو أغلق Dashboard لحفظها في session.json.");
            SetStatus("⚠️ تعذر تطبيق المعايرة الحية");
        }

        private async Task BoostVrProcessesAsync(int waitSeconds = 5)
        {
            string[] vrNames = { "vrserver", "vrcompositor", "vrmonitor", "ALVR Dashboard" };
            int boosted = 0;
            var boostedPids = new HashSet<int>();
            for (int i = 0; i < waitSeconds * 2; i++)
            {
                foreach (var n in vrNames)
                {
                    foreach (var p in Process.GetProcessesByName(n))
                    {
                        try
                        {
                            if (boostedPids.Contains(p.Id)) continue;
                            p.PriorityClass = ProcessPriorityClass.High;
                            boostedPids.Add(p.Id);
                            boosted++;
                        }
                        catch { }
                        finally { p.Dispose(); }
                    }
                }
                if (IsProcessRunning("vrserver") && IsProcessRunning("vrcompositor")) break;
                await Task.Delay(500);
            }
            if (boosted > 0)
                Log($"⚡ رُفعت أولوية {boosted} عملية VR نشطة إلى High بنجاح بعد التشغيل.");
        }

        private async Task StartByModeAsync(bool useUsb)
        {
            SelectMode(useUsb);
            await RunMainLaunchAsync();
        }

        private async Task StopAndRestoreAllAsync()
        {
            if (System.Threading.Interlocked.CompareExchange(ref _lifecycleOpActive, 1, 0) != 0)
            {
                Log("⏳ توجد عملية تشغيل/إيقاف قيد التنفيذ حالياً — انتظر اكتمالها أولاً.");
                return;
            }
            _isBusyOperation = true;
            try
            {
                SetStatus("⏳ جاري إيقاف جلسة VR وإرجاع كل الإعدادات...");
                await StopExistingVrSessionsAsync();
                bool restoreOk = await ToggleVrBoostAsync(false);

                bool stillVr = IsProcessRunning("vrserver") || IsProcessRunning("vrmonitor") || IsProcessRunning("vrcompositor");
                bool stillAlvr = IsProcessRunning("ALVR Dashboard");
                bool vrPathReadable = TryCheckDriverRegisteredInVrPathFile(GetOpenVrPathsFilePath(), _alvrDir, out bool stillReg, out string vrPathErr);
                bool driverConfirmedUnreg = vrPathReadable && !stillReg;

                if (!stillVr && !stillAlvr && driverConfirmedUnreg && restoreOk)
                {
                    SetStatus("✅ أُوقفت الجلسة وأُرجعت الإعدادات (تم التحقق)");
                    Log("✅ تحقق نهائي: SteamVR و ALVR متوقفان، وتعريف ALVR غير مسجّل في openvrpaths.vrpath، وأُرجعت إعدادات النظام.");
                }
                else
                {
                    string drvState = vrPathReadable ? (stillReg ? "ما زال مسجلاً" : "غير مسجّل") : $"تعذر القراءة ({vrPathErr})";
                    SetStatus("⚠️ اكتمل الإيقاف جزئياً — راجع السجل");
                    Log($"⚠️ تحقق الإيقاف: SteamVR={(stillVr ? "ما زال يعمل" : "متوقف")} | ALVR Dashboard={(stillAlvr ? "ما زال يعمل" : "متوقف")} | تعريف ALVR في openvrpaths.vrpath={drvState} | استعادة النظام={(restoreOk ? "تم التحقق" : "غير مكتملة")}.");
                }

                await RefreshHeaderDeviceStatusAsync();
                await WriteLiveConnectionNoteAsync("إيقاف وإرجاع كل شيء");
            }
            finally
            {
                _isBusyOperation = false;
                System.Threading.Interlocked.Exchange(ref _lifecycleOpActive, 0);
            }
        }

        private async Task RunMainLaunchAsync()
        {
            if (System.Threading.Interlocked.CompareExchange(ref _lifecycleOpActive, 1, 0) != 0)
            {
                Log("⏳ توجد عملية تشغيل/إصلاح قيد التنفيذ حالياً — انتظر اكتمالها أولاً.");
                return;
            }
            _isBusyOperation = true;
            try
            {
                if (IsProcessRunning("LM Studio"))
                    Log("⚠️ تنبيه VRAM: برنامج LM Studio مفتوح بالخلفية — أغلقه أو فرّغ الموديل إذا لاحظت تقطيعاً في VR.");

                CheckRadminVpnWarning();
                CheckForeignAdbConflict();
                CheckHandshakeErrorsAndNetworkCauses(logIfZero: false);

                string oxr = GetOpenXrActiveRuntime();
                if (string.IsNullOrEmpty(oxr) || !oxr.Contains("SteamVR", StringComparison.OrdinalIgnoreCase))
                    Log($"⚠️ تنبيه OpenXR: المشغّل النشط حالياً ليس SteamVR ({oxr ?? "غير محدد"}) — اضبطه من SteamVR → Settings → OpenXR.");

                if (_useUsb)
                {
                    _lastUsbSpeed = await Task.Run(() => UsbSpeedDetector.DetectQuestUsbSpeed());
                    if (!Dispatcher.HasShutdownStarted && !Dispatcher.HasShutdownFinished)
                        Dispatcher.Invoke(UpdatePresetLabels);
                    if (_lastUsbSpeed.Found && _lastUsbSpeed.IsUsb2OrSlower)
                        Log($"⚠️ فحص منفذ USB الحي: النظارة متصلة بسرعة {_lastUsbSpeed.SpeedLabelAr} (VID={_lastUsbSpeed.VendorId:X4} PID={_lastUsbSpeed.ProductId:X4} Port {_lastUsbSpeed.PortNumber}) — تم تقييد البت ريت بسقف آمن <= 180 Mbps لمنع تجمّد TCP.");
                    else if (_lastUsbSpeed.Found && _lastUsbSpeed.IsUsb3OrFaster)
                        Log($"✅ فحص منفذ USB الحي: النظارة متصلة بسرعة {_lastUsbSpeed.SpeedLabelAr} (VID={_lastUsbSpeed.VendorId:X4} PID={_lastUsbSpeed.ProductId:X4} Port {_lastUsbSpeed.PortNumber}).");
                }

                await StopExistingVrSessionsAsync();
                ClearSteamVrSafeModeFlags();

                // التأكد من تشغيل Steam.exe وتصفير AttemptingInit قبل فتح SteamVR
                await EnsureSteamRunningAsync();

                if (!_boostActive)
                    await ToggleVrBoostAsync(true);

                bool useSteamLinkWifi = !_useUsb && _chkUseSteamLink.IsChecked == true;

                _suppressAutoUnregister = true;
                try
                {
                    // تسجيل تعريف ALVR لكل من USB و Wi-Fi 6 LAN، وعزله فقط عند اختيار Steam Link الرسمي — مع التحقق الفعلي
                    bool driverRegOk = await SetAlvrDriverRegisteredAsync(!useSteamLinkWifi);
                    if (!driverRegOk)
                    {
                        string opLabel = useSteamLinkWifi ? "إلغاء تسجيل" : "تسجيل";
                        SetStatus($"❌ فشل التحقق من {opLabel} تعريف ALVR في openvrpaths.vrpath");
                        Log($"❌ أُوقف التشغيل لأن {opLabel} تعريف ALVR لم يُتحقَّق منه في openvrpaths.vrpath.");
                        return;
                    }

                    var preset = GetPresetSpec(_qualityIdx);
                    ApplyQualityPreset(preset, _useUsb);

                    if (_useUsb)
                    {
                        await StartUsbLinkAsync();
                    }
                    else if (useSteamLinkWifi)
                    {
                        if (_chkUseHotspot.IsChecked == true)
                            await SetHotspotAsync(true);

                        LaunchSteamVr();
                        await BoostVrProcessesAsync(6);
                        bool vrUp = IsProcessRunning("vrserver");
                        SetStatus(vrUp
                            ? "🟢 وضع Wi-Fi (Steam Link الرسمي) يعمل (تم التحقق من vrserver) — افتح Steam Link داخل النظارة"
                            : "⚠️ لم يُتحقَّق من بدء SteamVR (vrserver) — راجع السجل");
                    }
                    else
                    {
                        await StartWifiAlvrLinkAsync();
                    }
                }
                finally
                {
                    _suppressAutoUnregister = false;
                    _wasVrServerRunning = IsProcessRunning("vrserver");
                }

                await RefreshHeaderDeviceStatusAsync();
                string modeTag = _useUsb
                    ? "بعد تشغيل وضع USB (ALVR الأصلي)"
                    : (useSteamLinkWifi ? "بعد تشغيل وضع Wi-Fi (Steam Link)" : "بعد تشغيل وضع Wi-Fi 6 LAN (ALVR UDP)");
                await WriteLiveConnectionNoteAsync(modeTag);
            }
            finally
            {
                _isBusyOperation = false;
                System.Threading.Interlocked.Exchange(ref _lifecycleOpActive, 0);
            }
        }

        private async Task StartWifiAlvrLinkAsync()
        {
            if (_chkUseHotspot.IsChecked == true)
            {
                await SetHotspotAsync(true);
            }
            else
            {
                Log("📡 استخدام شبكتك المحلية المباشرة (1 Gbps Ethernet ↔ Wi-Fi 6 LAN) بدون Mobile Hotspot — أداء أعلى وأكثر استقراراً.");
            }

            await ApplyQuestPerformanceLockAsync();

            // تشغيل موحّد بدون سباق: Dashboard أولاً (مع open_close_steamvr_with_dashboard=false) ثم SteamVR مرة واحدة
            if (!IsProcessRunning("ALVR Dashboard")) LaunchAlvr();
            else Log("ℹ️ ALVR Dashboard مفتوح أصلاً.");

            await Task.Delay(800);
            if (!IsProcessRunning("vrserver")) LaunchSteamVr();

            SetStatus("⏳ بانتظار فتح سيرفر ALVR اللاسلكي (UDP 9943/9944)...");
            bool portReady = await WaitForAlvrPortAsync(10000);
            await BoostVrProcessesAsync(5);

            bool verifiedUp = portReady && IsProcessRunning("ALVR Dashboard") && IsProcessRunning("vrserver");
            var preset = GetPresetSpec(_qualityIdx);
            string brMode = _chkAdaptiveBitrate.IsChecked == true ? "Adaptive" : "CBR";
            SetStatus(verifiedUp
                ? $"🟢 Wi-Fi 6 LAN جاهز بعد التحقق ({preset.CodecLabel} {preset.BitrateMbps}Mbps {brMode} + DSCP EF) — افتح ALVR داخل النظارة الآن"
                : "⚠️ لم يكتمل التحقق من فتح سيرفر ALVR (9943) / SteamVR — تحقق من نافذة SteamVR أو راجع السجل");
            Log("ℹ️ الربط الحي (8082) يراقب الآن التأخير وفقد الحزم ويرسل InsertIdr فقط عند فقد حزم حقيقي.");
        }

        private void SelectMode(bool usb)
        {
            _useUsb = usb;
            StyleSelectCard(_usbCard, usb);
            StyleSelectCard(_wifiCard, !usb);
            UpdatePresetLabels();
        }

        private void SelectQuality(int idx)
        {
            _qualityIdx = idx;
            StyleSegment(_segBalanced, idx == 0);
            StyleSegment(_segFast, idx == 1);
            StyleSegment(_segMax, idx == 2);
            UpdatePresetLabels();
        }

        private static void StyleSelectCard(Border card, bool selected)
        {
            card.Background = new SolidColorBrush(selected ? Color.FromRgb(14, 34, 54) : Color.FromRgb(12, 20, 34));
            card.BorderBrush = new SolidColorBrush(selected ? Color.FromRgb(56, 189, 248) : Color.FromRgb(30, 46, 74));
            card.BorderThickness = new Thickness(selected ? 1.5 : 1);
        }

        private static void StyleSegment(Border seg, bool selected)
        {
            seg.Background = new SolidColorBrush(selected ? Color.FromRgb(18, 44, 68) : Colors.Transparent);
            seg.BorderBrush = new SolidColorBrush(selected ? Color.FromRgb(56, 189, 248) : Colors.Transparent);
            seg.BorderThickness = new Thickness(1);
        }

        private static UIElement MakeStepHeader(string num, string title, string hint)
            => MakeStepHeader(num, title, hint, out _);

        private static UIElement MakeStepHeader(string num, string title, string hint, out TextBlock hintBlock)
        {
            var g = new Grid();
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var left = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            left.Children.Add(new Border
            {
                Width = 22,
                Height = 22,
                CornerRadius = new CornerRadius(11),
                Background = new SolidColorBrush(Color.FromRgb(17, 42, 66)),
                Margin = new Thickness(0, 0, 8, 0),
                Child = new TextBlock { Text = num, FontSize = 11.5, FontWeight = FontWeights.Bold, Foreground = new SolidColorBrush(Color.FromRgb(56, 189, 248)), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center }
            });
            left.Children.Add(new TextBlock { Text = title, FontSize = 14, FontWeight = FontWeights.Bold, Foreground = Brushes.White, VerticalAlignment = VerticalAlignment.Center });
            Grid.SetColumn(left, 0);
            g.Children.Add(left);

            hintBlock = new TextBlock { Text = hint, FontSize = 11.5, Foreground = new SolidColorBrush(Color.FromRgb(100, 116, 139)), VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(hintBlock, 1);
            g.Children.Add(hintBlock);
            return g;
        }

        private static Border MakeModeCard(string title, string sub, string icon, string tag, Action onSelect)
        {
            var b = new Border
            {
                CornerRadius = new CornerRadius(12),
                Padding = new Thickness(16, 14, 16, 14),
                Cursor = System.Windows.Input.Cursors.Hand
            };
            var g = new Grid();
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var right = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            right.Children.Add(new Border
            {
                Width = 38,
                Height = 38,
                CornerRadius = new CornerRadius(10),
                Background = new SolidColorBrush(Color.FromRgb(18, 43, 66)),
                Margin = new Thickness(0, 0, 12, 0),
                Child = new TextBlock { Text = icon, FontSize = 16, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center }
            });
            var txt = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            txt.Children.Add(new TextBlock { Text = title, FontSize = 14.5, FontWeight = FontWeights.Bold, Foreground = Brushes.White });
            txt.Children.Add(new TextBlock { Text = sub, FontSize = 11.5, Foreground = new SolidColorBrush(Color.FromRgb(148, 163, 184)) });
            right.Children.Add(txt);
            Grid.SetColumn(right, 0);
            g.Children.Add(right);

            if (!string.IsNullOrEmpty(tag))
            {
                var badge = new TextBlock
                {
                    Text = tag,
                    FontSize = 11.5,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = new SolidColorBrush(Color.FromRgb(56, 189, 248)),
                    VerticalAlignment = VerticalAlignment.Center
                };
                Grid.SetColumn(badge, 1);
                g.Children.Add(badge);
            }

            b.Child = g;
            b.MouseLeftButtonUp += (_, _) => onSelect();
            return b;
        }

        private static Border MakeSegmentItem(string title, string sub, out TextBlock subText, Action onSelect)
        {
            var b = new Border
            {
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(10, 10, 10, 10),
                Cursor = System.Windows.Input.Cursors.Hand
            };
            var sp = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center };
            sp.Children.Add(new TextBlock { Text = title + "  ", FontSize = 13, FontWeight = FontWeights.SemiBold, Foreground = Brushes.White });
            subText = new TextBlock { Text = sub, FontSize = 12, FontWeight = FontWeights.Bold, Foreground = new SolidColorBrush(Color.FromRgb(56, 189, 248)) };
            sp.Children.Add(subText);
            b.Child = sp;
            b.MouseLeftButtonUp += (_, _) => onSelect();
            return b;
        }

        private static Border MakeCompactSegmentItem(string title, string sub, Action onSelect)
        {
            var b = new Border
            {
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(6, 7, 6, 7),
                Margin = new Thickness(2, 0, 2, 0),
                Cursor = System.Windows.Input.Cursors.Hand
            };
            var sp = new StackPanel { Orientation = Orientation.Vertical, HorizontalAlignment = HorizontalAlignment.Center };
            sp.Children.Add(new TextBlock { Text = title, FontSize = 12, FontWeight = FontWeights.SemiBold, Foreground = Brushes.White, HorizontalAlignment = HorizontalAlignment.Center });
            sp.Children.Add(new TextBlock { Text = sub, FontSize = 10.5, FontWeight = FontWeights.Bold, Foreground = new SolidColorBrush(Color.FromRgb(56, 189, 248)), HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 1, 0, 0) });
            b.Child = sp;
            b.MouseLeftButtonUp += (_, _) => onSelect();
            return b;
        }

        private static Border MakeAccordionHeader(string title, out TextBlock chevron)
        {
            var b = new Border
            {
                Background = new SolidColorBrush(Color.FromRgb(12, 20, 34)),
                BorderBrush = new SolidColorBrush(Color.FromRgb(30, 46, 74)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(16, 12, 16, 12),
                Cursor = System.Windows.Input.Cursors.Hand
            };
            var g = new Grid();
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            g.Children.Add(new TextBlock { Text = title, FontSize = 13, FontWeight = FontWeights.SemiBold, Foreground = new SolidColorBrush(Color.FromRgb(203, 213, 225)), VerticalAlignment = VerticalAlignment.Center });
            chevron = new TextBlock { Text = "⌄", FontSize = 14, Foreground = new SolidColorBrush(Color.FromRgb(148, 163, 184)), VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(chevron, 1);
            g.Children.Add(chevron);
            b.Child = g;
            return b;
        }

        private static Button MakeChromeBtn(string text, Action onClick, bool isClose = false)
        {
            var b = new Button
            {
                Content = text,
                Width = 42,
                Height = 36,
                Background = Brushes.Transparent,
                Foreground = new SolidColorBrush(Color.FromRgb(148, 163, 184)),
                BorderThickness = new Thickness(0),
                FontSize = 12,
                Cursor = System.Windows.Input.Cursors.Hand
            };
            b.MouseEnter += (_, _) => b.Background = new SolidColorBrush(isClose ? Color.FromRgb(220, 38, 38) : Color.FromRgb(30, 41, 59));
            b.MouseLeave += (_, _) => b.Background = Brushes.Transparent;
            b.Click += (_, _) => onClick();
            return b;
        }

        private Button MakeStyledButton(string text, Color bg, Color hoverBg, double height, double fontSize, Func<Task> onClick)
        {
            var tpl = new ControlTemplate(typeof(Button));
            var borderFactory = new FrameworkElementFactory(typeof(Border));
            borderFactory.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(Button.BackgroundProperty));
            borderFactory.SetValue(Border.CornerRadiusProperty, new CornerRadius(10));
            var contentFactory = new FrameworkElementFactory(typeof(ContentPresenter));
            contentFactory.SetValue(HorizontalAlignmentProperty, HorizontalAlignment.Center);
            contentFactory.SetValue(VerticalAlignmentProperty, VerticalAlignment.Center);
            borderFactory.AppendChild(contentFactory);
            tpl.VisualTree = borderFactory;

            var btn = new Button
            {
                Content = text,
                Height = height,
                Background = new SolidColorBrush(bg),
                Foreground = Brushes.White,
                BorderThickness = new Thickness(0),
                FontSize = fontSize,
                FontWeight = FontWeights.Bold,
                Cursor = System.Windows.Input.Cursors.Hand,
                Template = tpl
            };
            btn.MouseEnter += (_, _) => btn.Background = new SolidColorBrush(hoverBg);
            btn.MouseLeave += (_, _) => btn.Background = new SolidColorBrush(bg);
            btn.Click += async (_, _) =>
            {
                btn.IsEnabled = false;
                try { await onClick(); }
                catch (Exception ex) { Log("❌ خطأ غير متوقع: " + ex.Message); }
                finally { btn.IsEnabled = true; }
            };
            return btn;
        }

        // ---------------------------------------------------------------- المسارات والإعدادات

        private static JsonObject LoadConfig()
        {
            try
            {
                string p = Path.Combine(AppContext.BaseDirectory, "vrlink.config.json");
                if (File.Exists(p)) return JsonNode.Parse(File.ReadAllText(p), null, JsonDocOpts)?.AsObject();
            }
            catch { }
            return null;
        }

        private static string Cfg(JsonObject cfg, string key)
        {
            try
            {
                var v = cfg?[key]?.GetValue<string>();
                return string.IsNullOrWhiteSpace(v) ? null : v;
            }
            catch { return null; }
        }

        private static string ResolveRootDir()
        {
            var cur = new DirectoryInfo(AppContext.BaseDirectory);
            for (int i = 0; i < 6 && cur != null; i++)
            {
                if (Directory.Exists(Path.Combine(cur.FullName, "alvr")) || Directory.Exists(Path.Combine(cur.FullName, "adb")))
                    return cur.FullName;
                cur = cur.Parent;
            }
            return AppContext.BaseDirectory;
        }

        private static string ResolveSteamVrSettingsPath()
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam");
                string steamPath = key?.GetValue("SteamPath") as string;
                if (!string.IsNullOrEmpty(steamPath))
                {
                    string candidate = Path.Combine(steamPath.Replace('/', '\\'), "config", "steamvr.vrsettings");
                    if (File.Exists(candidate)) return candidate;
                }
            }
            catch { }
            string fallback = @"C:\Program Files (x86)\Steam\config\steamvr.vrsettings";
            return File.Exists(fallback) ? fallback : null;
        }

        private static string ResolveAfterburnerPath()
        {
            try
            {
                var procs = Process.GetProcessesByName("MSIAfterburner");
                try
                {
                    var running = procs.FirstOrDefault();
                    if (running != null)
                    {
                        try { if (!string.IsNullOrEmpty(running.MainModule?.FileName)) return running.MainModule.FileName; } catch { }
                    }
                }
                finally
                {
                    foreach (var p in procs) { try { p.Dispose(); } catch { } }
                }
            }
            catch { }
            foreach (var p in new[]
            {
                
                @"C:\Program Files (x86)\MSI Afterburner\MSIAfterburner.exe"
            })
            {
                if (File.Exists(p)) return p;
            }
            return null;
        }

        private string ResolveAlvrSessionPath()
        {
            var candidates = new List<string>();
            if (!string.IsNullOrEmpty(_alvrSessionOverride)) candidates.Add(_alvrSessionOverride);
            candidates.Add(Path.Combine(_alvrDir, "session.json"));
            candidates.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ALVR", "session.json"));
            candidates.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ALVR", "session.json"));
            return candidates.FirstOrDefault(File.Exists);
        }

        private static bool IsAdmin()
        {
            try
            {
                using var id = WindowsIdentity.GetCurrent();
                return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
            }
            catch { return false; }
        }

        private static bool IsProcessRunning(string name)
        {
            try
            {
                var procs = Process.GetProcessesByName(name);
                bool any = procs.Length > 0;
                foreach (var p in procs) { try { p.Dispose(); } catch { } }
                return any;
            }
            catch { return false; }
        }

        // ---------------------------------------------------------------- الاستعادة

        private void SaveRecoveryState()
        {
            try
            {
                var obj = new JsonObject
                {
                    ["originalPowerGuid"] = _originalPowerSchemeGuid,
                    ["boostActive"] = _boostActive,
                    ["autoConfigDisabled"] = _autoConfigDisabledByUs,
                    ["wlanInterface"] = _wlanInterfaceName,
                    ["hotspotStarted"] = _hotspotStartedByUs
                };
                File.WriteAllText(RecoveryStateFile, obj.ToJsonString(), new UTF8Encoding(false));
            }
            catch { }
        }

        private void ClearRecoveryState()
        {
            try { if (File.Exists(RecoveryStateFile)) File.Delete(RecoveryStateFile); } catch { }
        }

        private async Task RecoverFromCrashIfNeededAsync()
        {
            try
            {
                if (!File.Exists(RecoveryStateFile)) return;
                var obj = JsonNode.Parse(File.ReadAllText(RecoveryStateFile))?.AsObject();
                if (obj == null) { ClearRecoveryState(); return; }

                bool hadAutoOff = obj["autoConfigDisabled"]?.GetValue<bool>() == true;
                string iface = obj["wlanInterface"]?.GetValue<string>();
                bool hadBoost = obj["boostActive"]?.GetValue<bool>() == true;
                string origGuid = obj["originalPowerGuid"]?.GetValue<string>();
                bool hadHotspot = obj["hotspotStarted"]?.GetValue<bool>() == true;

                if (hadAutoOff && !string.IsNullOrEmpty(iface))
                {
                    await RunProcessAsync("netsh.exe", $"wlan set autoconfig enabled=yes interface=\"{iface}\"");
                    Log($"🛠️ [استعادة بعد إغلاق غير طبيعي] أُعيد تفعيل WLAN AutoConfig على ({iface}).");
                }
                if (hadBoost && !string.IsNullOrEmpty(origGuid))
                {
                    await RunProcessAsync("powercfg.exe", $"/setactive {origGuid}");
                    Log($"🛠️ [استعادة بعد إغلاق غير طبيعي] أُعيدت خطة الطاقة الأصلية ({origGuid}).");
                }
                if (hadHotspot)
                {
                    var mgr = GetTetheringManager();
                    if (mgr != null && mgr.TetheringOperationalState == TetheringOperationalState.On)
                    {
                        await mgr.StopTetheringAsync();
                        Log("🛠️ [استعادة بعد إغلاق غير طبيعي] أُوقف Hotspot الذي شغّلناه سابقاً.");
                    }
                }
                ClearRecoveryState();
            }
            catch (Exception ex) { Log("⚠️ تعذرت الاستعادة بعد إغلاق غير طبيعي: " + ex.Message); }
        }

        private void CleanupOnExitSync()
        {
            try
            {
                if (!IsProcessRunning("vrserver"))
                {
                    UnregisterAlvrDriverSync();
                }
                if (!IsProcessRunning("steam"))
                {
                    ResetSteamConfigAttemptingInit(logChanges: false);
                }
                if (_autoConfigDisabledByUs && !string.IsNullOrEmpty(_wlanInterfaceName))
                {
                    RunProcessSync("netsh.exe", $"wlan set autoconfig enabled=yes interface=\"{_wlanInterfaceName}\"");
                    _autoConfigDisabledByUs = false;
                }
                if (_boostActive && !string.IsNullOrEmpty(_originalPowerSchemeGuid))
                {
                    RunProcessSync("powercfg.exe", $"/setactive {_originalPowerSchemeGuid}");
                    _boostActive = false;
                }
                if (_hotspotStartedByUs)
                {
                    try
                    {
                        var mgr = GetTetheringManager();
                        if (mgr != null && mgr.TetheringOperationalState == TetheringOperationalState.On)
                            mgr.StopTetheringAsync().AsTask().Wait(3000);
                    }
                    catch { }
                    _hotspotStartedByUs = false;
                }
                ClearRecoveryState();
            }
            catch { }
        }

        private static void RunProcessSync(string exe, string args)
        {
            _ = RunProcessSyncWithExitCode(exe, args);
        }

        private static int RunProcessSyncWithExitCode(string exe, string args)
        {
            try
            {
                using var p = Process.Start(new ProcessStartInfo(exe, args) { UseShellExecute = false, CreateNoWindow = true });
                if (p == null) return -1;
                if (!p.WaitForExit(2500)) return -2;
                return p.ExitCode;
            }
            catch { return -1; }
        }

        // ---------------------------------------------------------------- وضع اللعب (الطاقة)

        private async Task<string> GetActivePowerSchemeGuidAsync()
        {
            var (code, outTxt) = await RunProcessAsync("powercfg.exe", "/getactivescheme");
            if (code == 0)
            {
                var m = Regex.Match(outTxt, @"([0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12})");
                if (m.Success) return m.Groups[1].Value;
            }
            return null;
        }

        private async Task<bool> ToggleVrBoostAsync(bool enable)
        {
            if (enable)
            {
                SetStatus("⏳ جاري تفعيل وضع اللعب...");
                bool powerOk = _boostActive;

                // نلتقط الخطة الحالية في كل مرة نبدأ فيها (إذا لم نكن مفعّلين) حتى لا نعتمد على قيمة قديمة
                if (!_boostActive)
                {
                    _originalPowerSchemeGuid = await GetActivePowerSchemeGuidAsync();
                    if (string.IsNullOrEmpty(_originalPowerSchemeGuid))
                    {
                        Log("⚠️ تعذر قراءة خطة الطاقة الحالية — لن أغيّرها حتى لا أعجز عن استعادتها.");
                        SetStatus("⚠️ لم تُغيَّر خطة الطاقة");
                    }
                }

                if (!string.IsNullOrEmpty(_originalPowerSchemeGuid) && !_boostActive)
                {
                    var (pcCode, pcOut) = await RunProcessAsync("powercfg.exe", $"/setactive {HighPerfGuid}");
                    string activeAfter = await GetActivePowerSchemeGuidAsync();
                    if (pcCode == 0 && string.Equals(activeAfter, HighPerfGuid, StringComparison.OrdinalIgnoreCase))
                    {
                        _boostActive = true;
                        powerOk = true;
                        SaveRecoveryState();
                        Log($"⚡ تم التبديل إلى High Performance بعد التحقق (خطتك الأصلية محفوظة: {_originalPowerSchemeGuid}).");
                    }
                    else
                    {
                        Log($"⚠️ لم يُتحقَّق من تفعيل خطة High Performance (exit={pcCode}, active={activeAfter ?? "؟"}): {pcOut}");
                    }
                }

                if (_chkKillAfterburner.IsChecked == true)
                {
                    int closed = 0, denied = 0;
                    foreach (var name in new[] { "MSIAfterburner", "RTSS", "RTSSHooksLoader64" })
                    {
                        foreach (var p in Process.GetProcessesByName(name))
                        {
                            try
                            {
                                if (name == "MSIAfterburner")
                                {
                                    try { var f = p.MainModule?.FileName; if (!string.IsNullOrEmpty(f)) _afterburnerExe = f; } catch { }
                                }
                                p.Kill();
                                closed++;
                                if (name == "MSIAfterburner") _killedAfterburner = true;
                            }
                            catch { denied++; }
                            finally { p.Dispose(); }
                        }
                    }
                    if (denied > 0)
                        Log("⚠️ تعذر إيقاف Afterburner/RTSS (تعمل بصلاحية مسؤول) — شغّل الأداة كمسؤول أو أغلقها يدوياً أو استثنِ SteamVR داخل RTSS.");
                    else if (closed > 0)
                        Log($"✅ أُوقف {closed} برنامج مراقبة مؤقتاً (المراوح الآن على المنحنى الافتراضي للكرت).");
                }

                int boosted = 0;
                foreach (var name in new[] { "vrserver", "vrcompositor", "vrmonitor", "ALVR Dashboard" })
                {
                    foreach (var p in Process.GetProcessesByName(name))
                    {
                        try { p.PriorityClass = ProcessPriorityClass.High; boosted++; } catch { }
                        finally { p.Dispose(); }
                    }
                }
                SetStatus(powerOk
                    ? "🟢 وضع اللعب مفعّل بعد التحقق (تُستعاد خطتك الأصلية تلقائياً عند الإغلاق)"
                    : "⚠️ لم يُتحقَّق من تفعيل خطة الطاقة High Performance — راجع السجل");
                Log($"ℹ️ رُفعت أولوية {boosted} عملية VR نشطة إلى High (العمليات غير المشغّلة الآن لا تتأثر).");
                return powerOk;
            }
            else
            {
                bool allRestored = true;
                if (_boostActive && !string.IsNullOrEmpty(_originalPowerSchemeGuid))
                {
                    var (pcCode, pcOut) = await RunProcessAsync("powercfg.exe", $"/setactive {_originalPowerSchemeGuid}");
                    string activeAfter = await GetActivePowerSchemeGuidAsync();
                    if (pcCode == 0 && string.Equals(activeAfter, _originalPowerSchemeGuid, StringComparison.OrdinalIgnoreCase))
                        Log($"🔄 استُعيدت خطة الطاقة الأصلية بعد التحقق ({_originalPowerSchemeGuid}).");
                    else
                    {
                        allRestored = false;
                        Log($"⚠️ لم يُتحقَّق من استعادة خطة الطاقة الأصلية (exit={pcCode}, active={activeAfter ?? "؟"}): {pcOut}");
                    }
                }
                _boostActive = false;

                if (_autoConfigDisabledByUs)
                {
                    await SetWlanAutoConfigAsync(true);
                    if (_autoConfigDisabledByUs) allRestored = false;
                }

                if (_hotspotStartedByUs)
                {
                    await SetHotspotAsync(false);
                    if (_hotspotStartedByUs) allRestored = false;
                }

                if (_killedAfterburner && !string.IsNullOrEmpty(_afterburnerExe) && File.Exists(_afterburnerExe)
                    && !IsProcessRunning("MSIAfterburner"))
                {
                    try { Process.Start(new ProcessStartInfo(_afterburnerExe) { UseShellExecute = true }); Log("🔁 أُعيد تشغيل MSI Afterburner."); } catch { }
                }
                _killedAfterburner = false;

                if (allRestored)
                {
                    ClearRecoveryState();
                    SetStatus("🔄 استُعيدت الإعدادات الأصلية بعد التحقق.");
                }
                else
                {
                    SetStatus("⚠️ لم تكتمل استعادة جميع إعدادات النظام — راجع السجل.");
                }
                return allRestored;
            }
        }

        // ---------------------------------------------------------------- البروفايلات

        private static JsonObject GetOrCreateObject(JsonObject parent, string key)
        {
            if (parent[key] is JsonObject o) return o;
            var n = new JsonObject();
            parent[key] = n;
            return n;
        }

        private void ApplyQualityPreset(PresetSpec preset, bool useUsb)
        {
            bool steamOk = ApplySteamLink(preset.EncodeWidth, preset.StreamFormatWidth, preset.BitrateMbps, preset.Sharp);
            bool alvrOk = ApplyAlvr(preset, useUsb);
            var actualRes = ReadSessionResolutionScales(ResolveAlvrSessionPath());
            RefreshSessionResolutionHint();
            bool useAdaptive = !useUsb && _chkAdaptiveBitrate.IsChecked == true;
            string brMode = useAdaptive ? "Adaptive" : "CBR";
            string proto = useUsb ? $"TCP (USB {brMode})" : $"UDP (Wi-Fi 6 LAN + {brMode} + DSCP EF)";
            string sgsrLabel = _chkUseSgsr.IsChecked == true ? "+SGSR" : "";
            string irLabel = _chkIntraRefresh.IsChecked == true ? "+IntraRefresh" : "";
            SetStatus($"بروفايل [{preset.CodecLabel} | {preset.Name} {preset.BitrateMbps}Mbps {brMode}] — SteamVR: {(steamOk ? "تم التحقق" : "لم يُطبَّق")} | ALVR: {(alvrOk ? "تم التحقق" : "لم يُطبَّق")}");
            Log($"🎚️ [{preset.CodecLabel} | {preset.Name} {preset.BitrateMbps}Mbps {brMode}] SteamVR={(steamOk ? $"SS=1.0 (Manual), SSFilter=On, Overlay=High, MotionSmooth=Off, Home=Off, encodeWidth={preset.EncodeWidth}" : "لم يُطبَّق")} | ALVR={(alvrOk ? $"{proto} + {preset.NvencPreset}/{preset.NvencMultiPass}/LowLat/SpatialAQ{irLabel} + 90Hz + Render {actualRes.RenderText} / Encode {actualRes.EncodeText} + Foveation=OFF + CAS({_liveSharpening:F2}, γ={_liveGamma:F2}){sgsrLabel}" : "لم يُطبَّق")}");
        }

        private bool ApplySteamLink(int encodeWidth, int streamFormatWidth, int bitrateMbps, double sharp)
        {
            if (string.IsNullOrEmpty(_steamVrSettings) || !File.Exists(_steamVrSettings))
            {
                Log("⚠️ steamvr.vrsettings غير موجود — تخطّينا تحديث SteamVR.");
                return false;
            }
            if (IsProcessRunning("vrserver") || IsProcessRunning("vrmonitor") || IsProcessRunning("vrcompositor"))
            {
                Log("⚠️ SteamVR شغّال — أغلقه ثم أعد المحاولة (SteamVR يعيد كتابة الملف عند إغلاقه فيضيع التعديل).");
                return false;
            }
            try
            {
                string bak = _steamVrSettings + ".vrlink.bak";
                if (!File.Exists(bak)) File.Copy(_steamVrSettings, bak);

                var root = JsonNode.Parse(File.ReadAllText(_steamVrSettings), null, JsonDocOpts)?.AsObject();
                if (root == null) { Log("⚠️ تعذرت قراءة steamvr.vrsettings."); return false; }

                var vl = GetOrCreateObject(root, "driver_vrlink");
                vl["automaticBandwidth"] = false;
                vl["automaticStreamFormatWidth"] = false;
                vl["encodeWidth"] = encodeWidth;
                vl["streamFormatWidth"] = streamFormatWidth;
                vl["targetBandwidth"] = bitrateMbps;
                vl["recommendedBandwidthMbit"] = bitrateMbps;
                bool useSharp = sharp > 0.001;
                vl["useSharpening"] = useSharp;
                vl["sharpeningStrength"] = sharp;

                // توحيد مصدر الدقة + أقصى وضوح للنصوص والشير (Desktop View / Overlays) + تعطيل SteamVR Home و Motion Smoothing
                var svr = GetOrCreateObject(root, "steamvr");
                svr["supersampleManualOverride"] = true;
                svr["supersampleScale"] = 1.0;
                svr["allowSupersampleFiltering"] = true;
                svr["overlayRenderQuality_2"] = 3;
                svr["motionSmoothing"] = false;
                svr["enableHomeApp"] = false;
                svr["doNotFadeToGrid"] = false;
                svr.Remove("maxRecommendedResolution");

                var dash = GetOrCreateObject(root, "dashboard");
                dash["enableDashboard"] = true;

                string tmpSteam = _steamVrSettings + ".tmp";
                File.WriteAllText(tmpSteam, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
                File.Move(tmpSteam, _steamVrSettings, true);

                // تحقق فعلي بإعادة قراءة steamvr.vrsettings
                var chk = JsonNode.Parse(File.ReadAllText(_steamVrSettings), null, JsonDocOpts)?.AsObject();
                var chkVl = chk?["driver_vrlink"];
                var chkSvr = chk?["steamvr"];
                bool verified = chkVl?["encodeWidth"]?.GetValue<int>() == encodeWidth
                    && chkVl?["targetBandwidth"]?.GetValue<int>() == bitrateMbps
                    && chkVl?["useSharpening"]?.GetValue<bool>() == useSharp
                    && Math.Abs((chkVl?["sharpeningStrength"]?.GetValue<double>() ?? -1) - sharp) < 0.005
                    && chkSvr?["allowSupersampleFiltering"]?.GetValue<bool>() == true
                    && Math.Abs((chkSvr?["supersampleScale"]?.GetValue<double>() ?? -1) - 1.0) < 0.001;
                if (!verified)
                    Log("⚠️ كُتب steamvr.vrsettings لكن إعادة القراءة لم تطابق القيم المتوقعة.");
                return verified;
            }
            catch (Exception ex)
            {
                Log("❌ فشل تحديث SteamVR: " + ex.Message);
                return false;
            }
        }

        private void RestoreSteamVrSettings()
        {
            try
            {
                if (string.IsNullOrEmpty(_steamVrSettings)) { Log("⚠️ مسار steamvr.vrsettings غير معروف."); return; }
                string bak = _steamVrSettings + ".vrlink.bak";
                if (!File.Exists(bak)) { Log("ℹ️ لا توجد نسخة احتياطية (لم يُطبَّق أي بروفايل بعد)."); return; }
                if (IsProcessRunning("vrserver") || IsProcessRunning("vrmonitor"))
                {
                    Log("⚠️ أغلق SteamVR أولاً ثم أعد المحاولة.");
                    return;
                }
                File.Copy(bak, _steamVrSettings, true);
                Log("↩️ استُعيد steamvr.vrsettings من النسخة الاحتياطية.");
                SetStatus("↩️ استُعيدت إعدادات SteamVR الأصلية");
            }
            catch (Exception ex) { Log("❌ فشل استعادة SteamVR: " + ex.Message); }
        }

        private bool ApplyAlvr(PresetSpec preset, bool useUsb)
        {
            if (IsProcessRunning("ALVR Dashboard"))
            {
                Log("⚠️ ALVR Dashboard مفتوح — أغلقه أولاً حتى لا يكتب فوق session.json.");
                return false;
            }
            string path = ResolveAlvrSessionPath();
            if (path == null)
            {
                Log("ℹ️ ملف ALVR session.json غير موجود — افتح ALVR Dashboard مرة واحدة ثم أغلقه وأعد الضغط، أو حدد المسار في vrlink.config.json (alvrSessionJson).");
                return false;
            }
            try
            {
                string bak = path + ".bak";
                if (!File.Exists(bak)) File.Copy(path, bak);

                var doc = JsonNode.Parse(File.ReadAllText(path), null, JsonDocOpts)?.AsObject();
                var ss = doc?["session_settings"] as JsonObject;
                if (ss == null)
                {
                    Log("⚠️ session.json لا يحتوي session_settings — بنية ملف مختلفة، لم أغيّر شيء.");
                    return false;
                }

                var missing = new List<string>();
                var video = ss["video"] as JsonObject;
                var conn = ss["connection"] as JsonObject;

                bool hasFps = video != null && video["preferred_fps"] != null;
                var bm = video?["bitrate"]?["mode"] as JsonObject;
                var pc = video?["preferred_codec"] as JsonObject;
                var sp = conn?["stream_protocol"] as JsonObject;

                if (!hasFps) missing.Add("video.preferred_fps");
                if (bm == null) missing.Add("video.bitrate.mode");
                if (pc == null) missing.Add("video.preferred_codec");
                if (sp == null) missing.Add("connection.stream_protocol");

                if (missing.Count > 0)
                {
                    Log("⚠️ لم أكتب شيئاً في ALVR لأن هذه المفاتيح غير موجودة بالشكل المتوقع (إصدار ALVR مختلف): " + string.Join(" , ", missing));
                    string hint = video?["bitrate"]?.ToJsonString() ?? "null";
                    Log("🔎 video.bitrate كما هو في ملفك: " + (hint.Length > 300 ? hint.Substring(0, 300) + "…" : hint));
                    return false;
                }

                // حراسة إضافية لسقف USB 2.0
                int effectiveBitrate = preset.BitrateMbps;
                if (useUsb && _lastUsbSpeed.IsUsb2OrSlower && effectiveBitrate > 180)
                    effectiveBitrate = 180;

                string targetProto = useUsb ? "Tcp" : "Udp";
                string targetCodec = preset.CodecVariant;
                bool useAdaptive = !useUsb && _chkAdaptiveBitrate.IsChecked == true;
                bool enableIntraRefresh = _chkIntraRefresh.IsChecked == true;
                double sharpVal = Math.Round(Math.Clamp(_liveSharpening, 0.0, 1.0), 3);
                double contrastVal = Math.Round(Math.Clamp(_liveContrast, -1.0, 1.0), 3);
                double brightVal = Math.Round(Math.Clamp(_liveBrightness, -1.0, 1.0), 3);
                double gammaVal = Math.Round(Math.Clamp(_liveGamma, 0.5, 2.0), 3); // الحيادي = 1.0 (لا يُسمح أبداً بـ 0.02)
                double satVal = Math.Round(Math.Clamp(_liveSaturation, 0.0, 1.0), 3);

                video["preferred_fps"] = 90.0;
                pc["variant"] = targetCodec;
                sp["variant"] = targetProto;

                // ضبط وضع البت ريت (ConstantMbps افتراضي على LAN النظيف، و Adaptive اختياري) و DSCP
                bm["ConstantMbps"] = effectiveBitrate;
                bm["variant"] = useAdaptive ? "Adaptive" : "ConstantMbps";
                if (bm["Adaptive"] is JsonObject adap)
                {
                    adap["saturation_multiplier"] = 0.95;
                    if (adap["max_throughput_mbps"] is JsonObject maxT) { maxT["enabled"] = true; maxT["content"] = effectiveBitrate; }
                    if (adap["min_throughput_mbps"] is JsonObject minT) { minT["enabled"] = true; minT["content"] = 40; }
                    if (adap["max_network_latency_ms"] is JsonObject maxN) { maxN["enabled"] = true; maxN["content"] = 12; }
                    if (adap["encoder_latency_limiter"] is JsonObject encLim) encLim["enabled"] = true;
                    if (adap["decoder_latency_limiter"] is JsonObject decLim)
                    {
                        decLim["enabled"] = true;
                        if (decLim["content"] is JsonObject decLimC) decLimC["max_decoder_latency_ms"] = 22;
                    }
                }
                if (conn["dscp"] is JsonObject dscpObj)
                {
                    if (useUsb)
                    {
                        dscpObj["set"] = false;
                    }
                    else
                    {
                        dscpObj["set"] = true;
                        if (dscpObj["content"] is JsonObject dscpContent) dscpContent["variant"] = "ExpeditedForwarding";
                    }
                }

                // فصل دقة الرندر (RTX 4080 SUPER: 1.30x-1.35x) عن دقة التشفير (Quest 3S XR2 Gen 2: 1.12x-1.20x أعلى من دقة الشاشة الأصلية لمنع تموّج الخطوط)
                if (video["emulated_headset_view_resolution"] is JsonObject ehr) { ehr["variant"] = "Scale"; ehr["Scale"] = preset.RenderScale; }
                if (video["transcoding_view_resolution"] is JsonObject tvr) { tvr["variant"] = "Scale"; tvr["Scale"] = preset.EncodeScale; }

                // تعطيل Foveated Encoding لمنع التموج البصري (Wavy Radial Warp) — دقة التشفير 1.12x-1.20x آمنة تماماً على XR2 Gen 2
                if (video["foveated_encoding"] is JsonObject fov)
                {
                    fov["enabled"] = false;
                }
                if (video["clientside_foveation"] is JsonObject csf) csf["enabled"] = false;

                // معايرة الألوان والحدة قبل التشفير (Pre-Encode CAS)
                if (video["color_correction"] is JsonObject ccObj)
                {
                    ccObj["enabled"] = true;
                    if (ccObj["content"] is JsonObject ccC)
                    {
                        ccC["sharpening"] = sharpVal;
                        ccC["contrast"] = contrastVal;
                        ccC["brightness"] = brightVal;
                        ccC["gamma"] = gammaVal;
                        ccC["saturation"] = satVal;
                    }
                }

                // معالجة لاحقة داخل النظارة: SuperSampling Quality (مضاد التموّج) + Sharpening Disabled (منع اهتزاز الخطوط البيضاء)
                if (video["clientside_post_processing"] is JsonObject cpp)
                {
                    cpp["enabled"] = true;
                    if (cpp["content"] is JsonObject cppC)
                    {
                        if (cppC["super_sampling"] is JsonObject ssObj) ssObj["variant"] = "Quality";
                        if (cppC["sharpening"] is JsonObject shObj) shObj["variant"] = "Disabled";
                    }
                }
                if (video["upscaling"] is JsonObject ups)
                {
                    ups["enabled"] = _chkUseSgsr.IsChecked == true;
                }

                // تفعيل 10-bit لـ HEVC فقط (8-bit لـ H.264 و AV1 Safe لمنع os error 10053) + NVENC حسب الترميز
                if (video["encoder_config"] is JsonObject enc)
                {
                    enc["use_10bit"] = preset.Use10Bit;
                    enc["server_overrides_use_10bit"] = preset.Use10Bit;
                    enc["use_full_range"] = true;
                    enc["server_overrides_use_full_range"] = true;
                    if (enc["rate_control_mode"] is JsonObject rcm) rcm["variant"] = "Cbr";
                    if (enc["h264_profile"] is JsonObject hp) hp["variant"] = "High";
                    if (enc["entropy_coding"] is JsonObject ec) ec["variant"] = "Cabac";
                    if (enc["nvenc"] is JsonObject nv)
                    {
                        if (nv["quality_preset"] is JsonObject nqp) nqp["variant"] = preset.NvencPreset;
                        if (nv["tuning_preset"] is JsonObject ntp) ntp["variant"] = "LowLatency";
                        if (nv["multi_pass"] is JsonObject nmp) nmp["variant"] = preset.NvencMultiPass;
                        if (nv["adaptive_quantization_mode"] is JsonObject naq) naq["variant"] = "Spatial";
                        nv["enable_intra_refresh"] = enableIntraRefresh;
                    }
                }

                // مزامنة openvr_config مباشرة أيضاً لتفادي أي قراءة أولية قديمة
                if (doc["openvr_config"] is JsonObject ovr)
                {
                    int ovrCodecId = targetCodec == "H264" ? 0 : targetCodec == "Hevc" ? 1 : 2;
                    ovr["codec"] = ovrCodecId;
                    ovr["use_10bit_encoder"] = preset.Use10Bit;
                    ovr["use_full_range_encoding"] = true;
                    ovr["enable_intra_refresh"] = enableIntraRefresh;
                    ovr["nvenc_quality_preset"] = preset.NvencPresetId;
                    ovr["nvenc_multi_pass"] = preset.NvencMultiPassId;
                    ovr["enable_foveated_encoding"] = false;
                    ovr["foveation_center_size_x"] = 0.0;
                    ovr["foveation_center_size_y"] = 0.0;
                    ovr["foveation_center_shift_x"] = 0.0;
                    ovr["foveation_center_shift_y"] = 0.0;
                    ovr["foveation_edge_ratio_x"] = 0.0;
                    ovr["foveation_edge_ratio_y"] = 0.0;
                    ovr["enable_color_correction"] = true;
                    ovr["brightness"] = brightVal;
                    ovr["contrast"] = contrastVal;
                    ovr["saturation"] = satVal;
                    ovr["gamma"] = gammaVal;
                    ovr["sharpening"] = sharpVal;
                }

                if (conn["wired_client_type"] is JsonObject wct)
                {
                    wct["variant"] = "Custom";
                    wct["Custom"] = "alvr.client.stable";
                }
                conn["wired_client_autolaunch"] = true;
                if (conn["client_discovery"]?["content"] is JsonObject cdc)
                    cdc["auto_trust_clients"] = true;

                // منع سباق التشغيل المزدوج لـ SteamVR: VR Link Pro يتولى تشغيل SteamVR مرة واحدة بشكل موحّد
                if (ss["extra"] is JsonObject extraObj)
                {
                    extraObj["open_setup_wizard"] = false;
                    if (extraObj["steamvr_launcher"] is JsonObject svrl)
                        svrl["open_close_steamvr_with_dashboard"] = false;
                }

                string tmpSession = path + ".tmp";
                File.WriteAllText(tmpSession, doc.ToJsonString(new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
                File.Move(tmpSession, path, true);

                // تحقق فعلي بإعادة القراءة (متغيرات منفصلة لتجنب تعليق Roslyn على سلاسل ?. الطويلة)
                var chk = JsonNode.Parse(File.ReadAllText(path), null, JsonDocOpts);
                var cSs = chk?["session_settings"];
                var cVid = cSs?["video"];
                var cEnc = cVid?["encoder_config"];
                var cNv = cEnc?["nvenc"];
                bool ok = true;
                if (cSs?["connection"]?["stream_protocol"]?["variant"]?.GetValue<string>() != targetProto) ok = false;
                if (cVid?["preferred_codec"]?["variant"]?.GetValue<string>() != targetCodec) ok = false;
                if (cVid?["bitrate"]?["mode"]?["ConstantMbps"]?.GetValue<int>() != effectiveBitrate) ok = false;
                if (Math.Abs((cVid?["emulated_headset_view_resolution"]?["Scale"]?.GetValue<double>() ?? -1) - preset.RenderScale) > 0.01) ok = false;
                if (Math.Abs((cVid?["transcoding_view_resolution"]?["Scale"]?.GetValue<double>() ?? -1) - preset.EncodeScale) > 0.01) ok = false;
                if (cVid?["foveated_encoding"]?["enabled"]?.GetValue<bool>() != false) ok = false;
                if (cEnc?["server_overrides_use_10bit"]?.GetValue<bool>() != preset.Use10Bit) ok = false;
                if (cEnc?["server_overrides_use_full_range"]?.GetValue<bool>() != true) ok = false;
                if (cNv?["quality_preset"]?["variant"]?.GetValue<string>() != preset.NvencPreset) ok = false;
                if (cNv?["multi_pass"]?["variant"]?.GetValue<string>() != preset.NvencMultiPass) ok = false;
                if (cNv?["enable_intra_refresh"]?.GetValue<bool>() != enableIntraRefresh) ok = false;
                if (cVid?["color_correction"]?["enabled"]?.GetValue<bool>() != true) ok = false;
                if (Math.Abs((cVid?["color_correction"]?["content"]?["sharpening"]?.GetValue<double>() ?? -1) - sharpVal) > 0.005) ok = false;
                var cCpp = cVid?["clientside_post_processing"];
                if (cCpp?["enabled"]?.GetValue<bool>() != true) ok = false;
                if (cCpp?["content"]?["super_sampling"]?["variant"]?.GetValue<string>() != "Quality") ok = false;
                if (cCpp?["content"]?["sharpening"]?["variant"]?.GetValue<string>() != "Disabled") ok = false;
                if (cSs?["connection"]?["wired_client_autolaunch"]?.GetValue<bool>() != true) ok = false;
                if (cSs?["extra"]?["steamvr_launcher"]?["open_close_steamvr_with_dashboard"]?.GetValue<bool>() != false) ok = false;
                if (!ok) Log("⚠️ كتبت الملف لكن إعادة القراءة لم تطابق — راجع session.json أو استرجع session.json.bak.");
                else Log($"✅ ALVR محدَّث ومُتحقَّق منه ({path}). نسخة احتياطية: session.json.bak");
                return ok;
            }
            catch (Exception ex)
            {
                Log("⚠️ تعذر تحديث ALVR session.json: " + ex.Message);
                return false;
            }
        }

        // ---------------------------------------------------------------- ADB / الكيبل

        private async Task<bool> CheckQuestUsbAsync()
        {
            if (!File.Exists(_adbExe))
            {
                SetStatus("❌ [ADB] adb.exe غير موجود");
                Log($"❌ [ADB]: لم يتم العثور على adb.exe في: {_adbExe} (تحقق من القرص/المجلد أو vrlink.config.json).");
                return false;
            }
            var (code, outTxt) = await RunProcessAsync(_adbExe, "devices");
            if (code != 0)
            {
                SetStatus("❌ [ADB] فشل تشغيل adb");
                Log($"❌ [ADB]: {outTxt}");
                return false;
            }
            var lines = outTxt.Split('\n').Select(l => l.Trim())
                .Where(l => l.Length > 0 && !l.StartsWith("List of") && !l.StartsWith("*")).ToList();
            if (lines.Count == 0)
            {
                SetStatus("⚠️ [كيبل USB] لا توجد نظارة متصلة");
                Log("⚠️ [كيبل USB]: لم يتم اكتشاف Quest 3S. تحقق من الكيبل (USB 3) وتفعيل Developer Mode.");
                return false;
            }
            if (lines.Any(l => l.EndsWith("unauthorized")))
            {
                SetStatus("⚠️ [تصريح النظارة] بانتظار موافقة USB Debugging");
                Log("👀 البس النظارة واضغط 'Always allow from this computer' ثم 'Allow'، وأعد المحاولة.");
                return false;
            }
            if (!lines.Any(l => l.EndsWith("device")))
            {
                var states = lines.Select(l =>
                {
                    int tab = l.LastIndexOf('\t');
                    return tab >= 0 && tab + 1 < l.Length ? l.Substring(tab + 1).Trim() : "unknown";
                });
                SetStatus("⚠️ [ADB] حالة الجهاز غير جاهزة");
                Log("⚠️ [ADB]: حالة الجهاز غير جاهزة (" + string.Join(" | ", states) + ")");
                return false;
            }
            Log("✅ [USB/ADB] النظارة متصلة ومصرّح لها (device).");
            return true;
        }

        private async Task CheckAlvrVersionsAsync()
        {
            try
            {
                string dash = File.Exists(_alvrExe) ? FileVersionInfo.GetVersionInfo(_alvrExe).ProductVersion : null;
                var (_, list) = await RunProcessAsync(_adbExe, "shell pm list packages alvr");
                var m = Regex.Match(list ?? "", @"package:(alvr[\w\.]*)");
                if (!m.Success) { Log("⚠️ تطبيق ALVR غير مثبت على النظارة — اضغط '📲 تثبيت ALVR على النظارة'."); return; }
                string pkg = m.Groups[1].Value;
                var (_, dump) = await RunProcessAsync(_adbExe, $"shell dumpsys package {pkg}");
                var vm = Regex.Match(dump ?? "", @"versionName=(\S+)");
                string client = vm.Success ? vm.Groups[1].Value : null;
                Log($"🔢 إصدار ALVR — Dashboard: {dash ?? "؟"} | النظارة ({pkg}): {client ?? "؟"}");
                if (dash != null && client != null)
                {
                    var a = Regex.Match(dash, @"(\d+)\.(\d+)");
                    var b = Regex.Match(client, @"(\d+)\.(\d+)");
                    if (a.Success && b.Success && (a.Groups[1].Value != b.Groups[1].Value || a.Groups[2].Value != b.Groups[2].Value))
                        Log("⚠️ إصدار ALVR على النظارة لا يطابق Dashboard — ثبّت APK من نفس حزمة Dashboard (زر 📲 تثبيت).");
                }
            }
            catch (Exception ex) { Log("⚠️ تعذر فحص إصدارات ALVR: " + ex.Message); }
        }

        private async Task ApplyQuestPerformanceLockAsync()
        {
            if (!File.Exists(_adbExe)) return;
            try
            {
                var (code, outTxt) = await RunProcessAsync(_adbExe, "devices", 4000);
                if (code != 0 || string.IsNullOrEmpty(outTxt)) return;
                bool hasDevice = outTxt.Split('\n').Any(l => l.Trim().EndsWith("\tdevice", StringComparison.Ordinal));
                if (!hasDevice)
                {
                    Log("ℹ️ لم يُكتشف جهاز ADB متصل — تخطي قفل أداء Quest 3S (طبيعي في وضع Wi-Fi بدون ADB لاسلكي).");
                    return;
                }

                var rCpu = await RunProcessAsync(_adbExe, "shell setprop debug.oculus.cpuLevel 4", 4000);
                var rGpu = await RunProcessAsync(_adbExe, "shell setprop debug.oculus.gpuLevel 4", 4000);
                if (rCpu.Code == 0 && rGpu.Code == 0)
                    Log("🚀 تم قفل أداء معالج وكرت Quest 3S عبر ADB (cpuLevel=4, gpuLevel=4) لمنع خفض التردد أثناء البث العالي.");
                else
                    Log($"ℹ️ تعذر تطبيق قفل أداء Quest 3S عبر ADB (غير حرج): {rCpu.Output} {rGpu.Output}");
            }
            catch (Exception ex)
            {
                Log("ℹ️ تخطي قفل أداء Quest 3S عبر ADB (غير حرج): " + ex.Message);
            }
        }

        private async Task StartUsbLinkAsync()
        {
            SetStatus("⏳ جاري فحص الكيبل وتجهيز ALVR USB...");
            if (File.Exists(_adbExe))
            {
                string foreignAdb = DetectForeignAdbProcess();
                if (!string.IsNullOrEmpty(foreignAdb))
                {
                    Log($"🔄 توحيد خدمة ADB: إيقاف النسخة الخارجية ({foreignAdb}) وتشغيل نسخة VR Link Pro الموحّدة...");
                    await RunProcessAsync(_adbExe, "kill-server", 5000);
                    await RunProcessAsync(_adbExe, "start-server", 8000);
                }
            }
            if (!await CheckQuestUsbAsync()) return;

            await CheckAlvrVersionsAsync();
            await ApplyQuestPerformanceLockAsync();

            // الكيبل يعتمد على آلية ALVR الأصلية فقط (wired_client_autolaunch=true في session.json)
            // — بدون adb forward أو monkey يدويين لمنع التضارب
            bool autolaunchVerified = IsWiredClientAutolaunchEnabled(ResolveAlvrSessionPath());
            if (!autolaunchVerified)
            {
                Log("⚠️ تعذر التحقق من wired_client_autolaunch=true في session.json — تأكد من إغلاق ALVR Dashboard وإعادة المحاولة.");
                SetStatus("⚠️ لم يُتحقَّق من wired_client_autolaunch=true في session.json");
                return;
            }
            Log("🔌 وضع الكيبل: تم التحقق من wired_client_autolaunch=true في session.json — الاعتماد على ALVR الأصلي لإدارة ADB وتشغيل التطبيق تلقائياً.");

            if (!IsProcessRunning("ALVR Dashboard")) LaunchAlvr();
            else Log("ℹ️ ALVR Dashboard مفتوح أصلاً.");

            // انتظار قصير لضمان تهيئة Dashboard قبل تشغيل SteamVR مرة واحدة (بدون سباق تشغيل مزدوج)
            await Task.Delay(800);
            if (!IsProcessRunning("vrserver")) LaunchSteamVr();

            SetStatus("⏳ بانتظار فتح سيرفر ALVR على منفذ 9943...");
            bool portReady = await WaitForAlvrPortAsync(10000);
            await BoostVrProcessesAsync(5);

            bool verifiedUp = portReady && IsProcessRunning("ALVR Dashboard") && IsProcessRunning("vrserver");
            SetStatus(verifiedUp
                ? "🟢 تم ربط Quest 3S عبر الكيبل وسيرفر ALVR مفتوح (9943) بعد التحقق — البس النظارة الآن"
                : "⚠️ لم يكتمل التحقق من فتح سيرفر ALVR (9943) / SteamVR — تحقق من نافذة SteamVR أو راجع السجل");
            Log("ℹ️ الربط الحي (8082) يراقب الآن التأخير وفقد الحزم ويرسل InsertIdr تلقائياً عند الحاجة.");
        }

        private async Task InstallApkAsync()
        {
            if (!await CheckQuestUsbAsync()) return;
            if (!File.Exists(_alvrApk))
            {
                SetStatus("❌ [ALVR APK] الملف غير موجود");
                Log($"❌ لم يتم العثور على {_alvrApk}");
                return;
            }
            SetStatus("⏳ جاري تثبيت تطبيق ALVR على النظارة...");
            var (code, outTxt) = await RunProcessAsync(_adbExe, $"install -r \"{_alvrApk}\"", 180000);
            if (code == 0 && outTxt.Contains("Success"))
            {
                SetStatus("✅ تم تثبيت تطبيق ALVR على النظارة (Library → Unknown Sources)");
                Log("✅ تم التثبيت بنجاح.");
                await CheckAlvrVersionsAsync();
            }
            else
            {
                SetStatus("❌ فشل تثبيت APK");
                Log($"❌ [ADB Install]: {outTxt}");
            }
        }

        private async Task RunLiveDiagnosticAsync()
        {
            SetStatus("⏳ جاري الفحص (USB IOCTL + ALVR 8082 + الشبكة)...");
            Log("--- بدء الفحص الشامل ---");

            _lastUsbSpeed = await Task.Run(() => UsbSpeedDetector.DetectQuestUsbSpeed());
            if (!Dispatcher.HasShutdownStarted && !Dispatcher.HasShutdownFinished)
                Dispatcher.Invoke(UpdatePresetLabels);
            if (_lastUsbSpeed.Found)
                Log($"🔌 فحص USB IOCTL: {_lastUsbSpeed.SpeedLabelAr} (VID={_lastUsbSpeed.VendorId:X4}, PID={_lastUsbSpeed.ProductId:X4}, Port={_lastUsbSpeed.PortNumber})");
            else
                Log("🔌 فحص USB IOCTL: لم تُكتشف نظارة Meta (VID=2833) على منافذ USB حالياً.");

            CheckRadminVpnWarning();
            CheckForeignAdbConflict();
            CheckHandshakeErrorsAndNetworkCauses(logIfZero: true);

            if (!File.Exists(_adbExe))
            {
                Log($"⚠️ adb.exe غير موجود: {_adbExe}");
            }
            else
            {
                var (_, devs) = await RunProcessAsync(_adbExe, "devices");
                bool connected = devs.Split('\n').Any(l => l.Trim().EndsWith("\tdevice"));
                if (!connected)
                {
                    Log("🔌 USB/ADB: لا توجد نظارة متصلة/مصرّح لها.");
                }
                else
                {
                    var (_, power) = await RunProcessAsync(_adbExe, "shell dumpsys power");
                    var wm = Regex.Match(power ?? "", @"mWakefulness=(\w+)");
                    string wake = wm.Success ? wm.Groups[1].Value : "غير معروف";
                    var (_, fwd) = await RunProcessAsync(_adbExe, "forward --list");
                    var (_, ipOut) = await RunProcessAsync(_adbExe, "shell ip -f inet addr show wlan0");

                    Log($"🔌 USB/ADB: متصل | حالة النظارة: {wake}");
                    Log($"🔁 ADB Forward (بإدارة ALVR): {SanitizeAdbForwardList(fwd)}");
                    await CheckAlvrVersionsAsync();

                    var ipMatch = Regex.Match(ipOut ?? "", @"inet\s+(\d+\.\d+\.\d+\.\d+)");
                    if (!ipMatch.Success)
                    {
                        Log("ℹ️ النظارة غير متصلة بواي فاي — لا يوجد قياس بنق محلي (طبيعي عند استخدام الكيبل فقط).");
                    }
                    else if (wake.Equals("Asleep", StringComparison.OrdinalIgnoreCase))
                    {
                        Log("⚠️ النظارة في وضع السكون (Asleep) — البسها لتستيقظ ثم أعد الفحص (البنق وقت السكون غير ممثّل).");
                    }
                    else
                    {
                        string qip = ipMatch.Groups[1].Value;
                        Log("📶 اختبار بنق إلى النظارة عبر الواي فاي المحلي — 30 حزمة × 1400 بايت. (هذا مسار الواي فاي فقط، وليس الكيبل)");
                        var st = await PingStatsAsync(qip, 30, 1400);
                        if (st.Received == 0) Log("⚠️ لا استجابة من النظارة على الشبكة المحلية.");
                        else Log($"📊 Min={st.Min}ms | Avg={st.Avg:F1}ms | Max={st.Max}ms | Jitter≈{st.Max - st.Min}ms | فقد={st.LossPct:F0}%");
                    }
                }
            }

            var snap = _telemetryClient.GetSnapshot();
            if (snap.Connected && snap.HasStats)
                Log($"📡 قياس ALVR الحي (8082): {snap.ClientFps:F0} FPS | الكلي={snap.TotalLatencyMs:F1}ms (تشفير={snap.EncoderMs:F1} / شبكة={snap.NetworkMs:F1} / فك={snap.DecoderMs:F1} / طابور={snap.DecoderQueueMs:F1}) | {snap.BitrateMbps:F0}Mbps | فقد={snap.PacketsLostPerSec}/ث | Auto-IDR={snap.AutoIdrCount}");
            else
                Log($"📡 قياس ALVR الحي (8082): {(snap.Connected ? "متصل (بانتظار البث)" : "غير متصل (السيرفر متوقف)")}");

            bool alvrRunning = IsProcessRunning("ALVR Dashboard");
            bool vrRunning = IsProcessRunning("vrserver");
            bool alvrReg = IsAlvrDriverRegistered();
            string alvrRegLabel = alvrReg
                ? "مسجّل ✅"
                : (!vrRunning ? "معزول أثناء الخمول (حماية Steam Watchdog ✅ — يُسجّل تلقائياً عند التشغيل)" : "غير مسجّل");
            Log($"🎮 ALVR Dashboard: {(alvrRunning ? "يعمل" : "متوقف")} | SteamVR: {(vrRunning ? "يعمل" : "متوقف")} | تعريف ALVR في SteamVR: {alvrRegLabel}");
            await WriteLiveConnectionNoteAsync("بعد الفحص الحي");
            SetStatus("✅ اكتمل الفحص وحُدّثت نوتة المعطيات");
        }

        private async Task<string> WriteLiveConnectionNoteAsync(string trigger)
        {
            string notePath = Path.Combine(_rootDir, "VR_LIVE_STATUS.txt");
            try
            {
                var preset = GetPresetSpec(_qualityIdx);
                var actualRes = ReadSessionResolutionScales(ResolveAlvrSessionPath());
                var snap = _telemetryClient.GetSnapshot();
                var sb = new StringBuilder();
                sb.AppendLine("============================================================");
                sb.AppendLine("  VR LINK PRO — نوتة حالة الاتصال الحية (تحديث تلقائي)");
                sb.AppendLine("============================================================");
                sb.AppendLine($"الوقت: {DateTime.Now:yyyy-MM-dd HH:mm:ss} | السبب: {trigger}");
                string modeDesc = _useUsb ? "USB (ALVR الأصلي)" : (_chkUseSteamLink.IsChecked == true ? "Wi-Fi (Steam Link)" : "Wi-Fi 6 LAN (ALVR UDP)");
                sb.AppendLine($"الوضع المختار: {modeDesc} | الترميز: {preset.CodecLabel} | البروفايل: {preset.Name} {preset.BitrateMbps}Mbps (دقة session.json الفعلية: Render {actualRes.RenderText} / Encode {actualRes.EncodeText}) | صلاحية مسؤول: {(IsAdmin() ? "نعم" : "لا")}");
                sb.AppendLine();

                // 1) حالة النظارة عبر USB IOCTL و ADB
                sb.AppendLine("[1] حالة النظارة (Meta Quest 3S / USB IOCTL / ADB)");
                sb.AppendLine($"  - سرعة منفذ USB الحقيقية (IOCTL): {(_lastUsbSpeed.Found ? $"{_lastUsbSpeed.SpeedLabelAr} (VID={_lastUsbSpeed.VendorId:X4} PID={_lastUsbSpeed.ProductId:X4} Port {_lastUsbSpeed.PortNumber})" : "غير مكتشفة حالياً")}");
                string foreignAdb = DetectForeignAdbProcess();
                sb.AppendLine($"  - تعارض adb.exe خارجي (SideQuest): {(string.IsNullOrEmpty(foreignAdb) ? "لا يوجد ✅" : $"مكتشف ⚠️ ({foreignAdb})")}");
                if (!File.Exists(_adbExe))
                {
                    sb.AppendLine("  - adb.exe غير موجود");
                }
                else
                {
                    var (_, devs) = await RunProcessAsync(_adbExe, "devices", 5000);
                    var devLine = (devs ?? "").Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.EndsWith("\tdevice") || l.EndsWith("\tunauthorized"));
                    string adbConnLabel = string.IsNullOrEmpty(devLine)
                        ? "غير متصل"
                        : (devLine.EndsWith("\tdevice") ? "متصل ومصرّح (device)" : "بانتظار التصريح (unauthorized)");
                    sb.AppendLine($"  - اتصال USB/ADB: {adbConnLabel}");
                    if (!string.IsNullOrEmpty(devLine) && devLine.EndsWith("\tdevice"))
                    {
                        var (_, batt) = await RunProcessAsync(_adbExe, "shell dumpsys battery", 5000);
                        var bm = Regex.Match(batt ?? "", @"level:\s*(\d+)");
                        var (_, pwr) = await RunProcessAsync(_adbExe, "shell dumpsys power", 5000);
                        var wm = Regex.Match(pwr ?? "", @"mWakefulness=(\w+)");
                        var (_, fwd) = await RunProcessAsync(_adbExe, "forward --list", 5000);
                        var (_, ipOut) = await RunProcessAsync(_adbExe, "shell ip -f inet addr show wlan0", 5000);
                        var ipm = Regex.Match(ipOut ?? "", @"inet\s+(\d+\.\d+\.\d+\.\d+)");
                        var (_, pkgOut) = await RunProcessAsync(_adbExe, "shell dumpsys package alvr.client.stable", 5000);
                        var vm = Regex.Match(pkgOut ?? "", @"versionName=(\S+)");
                        var (_, osOut) = await RunProcessAsync(_adbExe, "shell getprop ro.build.display.id", 5000);

                        sb.AppendLine($"  - نظام النظارة: {(osOut ?? "").Trim()}");
                        sb.AppendLine($"  - البطارية: {(bm.Success ? bm.Groups[1].Value + "%" : "؟")} | الاستيقاظ: {(wm.Success ? wm.Groups[1].Value : "؟")}");
                        sb.AppendLine($"  - تطبيق ALVR بالنظارة: {(vm.Success ? "alvr.client.stable v" + vm.Groups[1].Value : "غير مثبت")}");
                        sb.AppendLine($"  - منافذ ADB Forward (بإدارة ALVR): {SanitizeAdbForwardList(fwd)}");
                        sb.AppendLine($"  - واي فاي النظارة: {(ipm.Success ? "متصل بواي فاي" : "غير متصل بواي فاي")}");
                    }
                }
                sb.AppendLine();

                // 2) حالة ALVR و SteamVR و Steam + القياس الحي 8082
                sb.AppendLine("[2] حالة ALVR و SteamVR و Steam + القياس الحي (127.0.0.1:8082)");
                bool steamRunning = IsProcessRunning("steam");
                bool attemptingInitStuck = IsSteamAttemptingInitStuck();
                string showLaunchWarn = DetectUnresolvedShowLaunchOption();
                sb.AppendLine($"  - Steam.exe: {(steamRunning ? "يعمل ✅" : "متوقف ⚪")}");
                sb.AppendLine($"  - Steam config.vdf AttemptingInit: {(attemptingInitStuck ? "\"1\" (عالق ⚠️ — اضغط '🔄 إصلاح وإنعاش Steam')" : "\"0\" (سليم ✅)")}");
                sb.AppendLine($"  - نافذة ShowLaunchOption (console_log.txt): {(string.IsNullOrEmpty(showLaunchWarn) ? "لا يوجد تعليق ✅" : $"معلّقة ⚠️ ({showLaunchWarn}) — اضغط '🔄 إصلاح وإنعاش Steam' ثم شغّل عبر '▶ تشغيل VR مباشر'")}");
                sb.AppendLine($"  - ALVR Dashboard: {(IsProcessRunning("ALVR Dashboard") ? "يعمل" : "متوقف")}");
                sb.AppendLine($"  - SteamVR (vrserver / vrcompositor): {(IsProcessRunning("vrserver") ? "يعمل" : "متوقف")} / {(IsProcessRunning("vrcompositor") ? "يعمل" : "متوقف")}");
                sb.AppendLine($"  - منفذ سيرفر ALVR (9943/9944): {(IsAlvrPortOpen() ? "مفتوح ويستمع ✅" : "مغلق ⚪")}");
                if (snap.Connected && snap.HasStats)
                {
                    sb.AppendLine($"  - قياس حي (8082): متصل ✅ | ClientFPS={snap.ClientFps:F1} | ServerFPS={snap.ServerFps:F1} | Bitrate={snap.BitrateMbps:F1}Mbps");
                    sb.AppendLine($"  - التأخير (ms): Total={snap.TotalLatencyMs:F1} | Enc={snap.EncoderMs:F1} | Net={snap.NetworkMs:F1} | Dec={snap.DecoderMs:F1} | DecQueue={snap.DecoderQueueMs:F1}");
                    sb.AppendLine($"  - فقد الحزم والإنعاش: Lost/s={snap.PacketsLostPerSec} | LostTotal={snap.PacketsLostTotal} | Auto-IDR={snap.AutoIdrCount} | HMD Batt={(snap.BatteryHmd >= 0 ? snap.BatteryHmd + "%" : "؟")}");
                }
                else
                {
                    sb.AppendLine($"  - قياس حي (8082): {(snap.Connected ? "متصل (بانتظار البث)" : "غير متصل ⚪")}");
                }
                string oxrRt = GetOpenXrActiveRuntime();
                sb.AppendLine($"  - OpenXR ActiveRuntime: {(string.IsNullOrEmpty(oxrRt) ? "غير محدد ⚠️" : oxrRt)}");
                bool alvrReg = IsAlvrDriverRegistered();
                bool vrRunningNote = IsProcessRunning("vrserver");
                string alvrRegNote = alvrReg
                    ? "مسجّل (ALVR USB / Wi-Fi 6 LAN)"
                    : (_chkUseSteamLink.IsChecked == true
                        ? "معزول (Steam Link)"
                        : (vrRunningNote ? "غير مسجّل ⚠️" : "معزول أثناء الخمول (حماية Steam Watchdog ✅ — يُسجّل تلقائياً عند التشغيل)"));
                sb.AppendLine($"  - تعريف ALVR في SteamVR: {alvrRegNote}");
                if (!string.IsNullOrEmpty(_steamVrSettings) && File.Exists(_steamVrSettings))
                {
                    string svrTxt = File.ReadAllText(_steamVrSettings);
                    bool safeBlocked = svrTxt.Contains("\"blocked_by_safe_mode\" : true") || svrTxt.Contains("\"blocked_by_safe_mode\": true");
                    sb.AppendLine($"  - حظر SteamVR Safe Mode: {(safeBlocked ? "محجوب ⚠️ (سيُزال تلقائياً عند التشغيل)" : "سليم ✅")}");
                }

                string sPath = ResolveAlvrSessionPath();
                if (!string.IsNullOrEmpty(sPath) && File.Exists(sPath))
                {
                    try
                    {
                        var doc = JsonNode.Parse(File.ReadAllText(sPath), null, JsonDocOpts)?.AsObject();
                        var ss = doc?["session_settings"] as JsonObject;
                        var vidNode = ss?["video"];
                        var encNode = vidNode?["encoder_config"];
                        var nvNode = encNode?["nvenc"];
                        var ccNode = vidNode?["color_correction"];
                        string proto = ss?["connection"]?["stream_protocol"]?["variant"]?.ToString() ?? "؟";
                        string codec = vidNode?["preferred_codec"]?["variant"]?.ToString() ?? "؟";
                        string fps = vidNode?["preferred_fps"]?.ToString() ?? "؟";
                        string bMode = vidNode?["bitrate"]?["mode"]?["variant"]?.ToString() ?? "؟";
                        string mbps = vidNode?["bitrate"]?["mode"]?["ConstantMbps"]?.ToString() ?? "؟";
                        string fovEn = vidNode?["foveated_encoding"]?["enabled"]?.ToString() ?? "؟";
                        string tenBitOv = encNode?["server_overrides_use_10bit"]?.ToString() ?? "؟";
                        string fullRngOv = encNode?["server_overrides_use_full_range"]?.ToString() ?? "؟";
                        string nvPreset = nvNode?["quality_preset"]?["variant"]?.ToString() ?? "؟";
                        string nvMp = nvNode?["multi_pass"]?["variant"]?.ToString() ?? "؟";
                        string intraRef = nvNode?["enable_intra_refresh"]?.ToString() ?? "؟";
                        string ccEn = ccNode?["enabled"]?.ToString() ?? "؟";
                        string ccSharp = ccNode?["content"]?["sharpening"]?.ToString() ?? "؟";
                        string ccGamma = ccNode?["content"]?["gamma"]?.ToString() ?? "؟";
                        var cppNode = vidNode?["clientside_post_processing"];
                        string cppEn = cppNode?["enabled"]?.ToString() ?? "؟";
                        string cppSs = cppNode?["content"]?["super_sampling"]?["variant"]?.ToString() ?? "؟";
                        string cppSharp = cppNode?["content"]?["sharpening"]?["variant"]?.ToString() ?? "؟";
                        string dscpSet = ss?["connection"]?["dscp"]?["set"]?.ToString() ?? "؟";
                        var clients = doc?["client_connections"] is JsonObject cc ? string.Join(", ", cc.Select(kv => kv.Key)) : "";
                        sb.AppendLine($"  - إعدادات session.json: Protocol={proto} | Codec={codec} | FPS={fps} | BitrateMode={bMode} ({mbps}Mbps) | Render={actualRes.RenderText} / Encode={actualRes.EncodeText} | Fov={fovEn} | 10bitOv={tenBitOv} | FullRangeOv={fullRngOv} | NVENC={nvPreset}/{nvMp} | IntraRefresh={intraRef} | CAS={ccEn}({ccSharp}, γ={ccGamma}) | ClientPP={cppEn}({cppSs}/{cppSharp}) | DSCP={dscpSet}");
                        sb.AppendLine($"  - النظارات المسجلة بـ ALVR: {(string.IsNullOrEmpty(clients) ? "لا يوجد بعد (بانتظار لبس النظارة)" : clients)}");
                    }
                    catch (Exception ex) { sb.AppendLine("  - خطأ قراءة session.json: " + ex.Message); }
                }
                else sb.AppendLine("  - session.json: غير موجود");

                string crashPath = Path.Combine(_alvrDir, "crash_log.txt");
                var hsStats = CountHandshakeErrors(crashPath);
                sb.AppendLine($"  - عدّاد أخطاء Handshake (crash_log.txt): الإجمالي={hsStats.Total} (os error 10053: {hsStats.Error10053} | os error 10054: {hsStats.Error10054})");
                if (hsStats.Total > 0)
                {
                    string hsCauses = BuildHandshakeCausesSummary(out _);
                    sb.AppendLine($"  - فحص أسباب Handshake: {hsCauses}");
                }
                if (File.Exists(crashPath) && new FileInfo(crashPath).Length > 0)
                {
                    var crashTail = ReadTailLinesShared(crashPath, 8);
                    sb.AppendLine("  - ⚠️ ALVR crash_log.txt غير فارغ:");
                    foreach (var l in crashTail) sb.AppendLine("    " + SanitizeSensitiveText(l));
                }
                else sb.AppendLine("  - ALVR crash_log.txt: سليم (0 أخطاء)");
                sb.AppendLine();

                // 3) الشبكة والنظام وبرامج الخلفية
                sb.AppendLine("[3] الشبكة والطاقة وبرامج الخلفية");
                string radmin = DetectActiveRadminVpn();
                var activeNics = DetectActiveNetworkAdapters();
                sb.AppendLine($"  - Radmin VPN: {(string.IsNullOrEmpty(radmin) ? "غير نشط ✅" : $"نشط ⚠️ ({radmin} — قد يربك اكتشاف LAN)")}");
                sb.AppendLine($"  - كروت الشبكة النشطة (IPv4): {activeNics.Count}{(activeNics.Count > 1 ? $" ⚠️ تعدد كروت ({string.Join(" / ", activeNics)})" : "")}");
                var mgr = GetTetheringManager();
                string hsState = mgr == null ? "غير متاح (لا يوجد إنترنت)" : (mgr.TetheringOperationalState == TetheringOperationalState.On ? "شغّال 🟢" : "متوقف ⚪");
                sb.AppendLine($"  - Windows Mobile Hotspot: {hsState} | WLAN AutoConfig معطّل بواسطتنا: {(_autoConfigDisabledByUs ? "نعم" : "لا")}");
                var (_, pwrScheme) = await RunProcessAsync("powercfg.exe", "/getactivescheme", 5000);
                sb.AppendLine($"  - خطة الطاقة الحالية: {(pwrScheme ?? "").Trim()}");
                sb.AppendLine($"  - برامج مؤثرة نشطة: Afterburner={(IsProcessRunning("MSIAfterburner") ? "يعمل" : "لا")} | RTSS={(IsProcessRunning("RTSS") ? "يعمل" : "لا")} | LM Studio={(IsProcessRunning("LM Studio") ? "يعمل ⚠️" : "لا")}");
                sb.AppendLine();

                // 4) آخر 20 سطر من سجل VR Link Pro
                sb.AppendLine("[4] آخر أحداث سجل VR Link Pro");
                if (File.Exists(_logFile))
                {
                    foreach (var line in ReadTailLinesShared(_logFile, 20))
                        sb.AppendLine("  " + SanitizeSensitiveText(line));
                }

                File.WriteAllText(notePath, SanitizeSensitiveText(sb.ToString()), new UTF8Encoding(false));
                Log($"📝 حُدّثت نوتة حالة الاتصال الحية: {notePath}");
            }
            catch (Exception ex) { Log("⚠️ تعذر كتابة نوتة الحالة: " + ex.Message); }
            return notePath;
        }

        public static string[] ReadTailLinesShared(string path, int maxLines)
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path) || maxLines <= 0)
                return Array.Empty<string>();
            var ring = new Queue<string>(maxLines + 1);
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var sr = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            string line;
            while ((line = sr.ReadLine()) != null)
            {
                if (ring.Count == maxLines) ring.Dequeue();
                ring.Enqueue(line);
            }
            return ring.ToArray();
        }

        private static async Task<(int Received, long Min, long Max, double Avg, double LossPct)> PingStatsAsync(string ip, int count, int size)
        {
            var times = new List<long>();
            int lost = 0;
            var buf = new byte[size];
            var opts = new PingOptions(64, false);
            using var ping = new Ping();
            for (int i = 0; i < count; i++)
            {
                try
                {
                    var r = await ping.SendPingAsync(ip, 1000, buf, opts);
                    if (r.Status == IPStatus.Success) times.Add(r.RoundtripTime); else lost++;
                }
                catch { lost++; }
                await Task.Delay(40);
            }
            if (times.Count == 0) return (0, 0, 0, 0, 100);
            return (times.Count, times.Min(), times.Max(), times.Average(), 100.0 * lost / count);
        }

        // ---------------------------------------------------------------- Wi-Fi / Hotspot

        private static string FindWlanInterfaceName()
        {
            try
            {
                var nic = NetworkInterface.GetAllNetworkInterfaces()
                    .Where(n => n.NetworkInterfaceType == NetworkInterfaceType.Wireless80211)
                    .Where(n =>
                    {
                        string d = n.Description ?? "";
                        string nm = n.Name ?? "";
                        return !d.Contains("Virtual", StringComparison.OrdinalIgnoreCase)
                            && !d.Contains("Direct", StringComparison.OrdinalIgnoreCase)
                            && !nm.StartsWith("Local Area Connection", StringComparison.OrdinalIgnoreCase);
                    })
                    .OrderByDescending(n => n.OperationalStatus == OperationalStatus.Up)
                    .FirstOrDefault();
                return nic?.Name;
            }
            catch { return null; }
        }

        private async Task SetWlanAutoConfigAsync(bool enable)
        {
            string iface = enable && !string.IsNullOrEmpty(_wlanInterfaceName) ? _wlanInterfaceName : FindWlanInterfaceName();
            if (string.IsNullOrEmpty(iface))
            {
                Log("⚠️ [Wi-Fi]: لم أجد كرت واي فاي حقيقي على هذا الجهاز — لا شيء لتعطيله.");
                return;
            }
            if (!enable && !IsAdmin())
            {
                SetStatus("⚠️ يتطلب صلاحية مسؤول");
                Log("⚠️ [صلاحيات]: تعطيل WLAN AutoConfig يتطلب تشغيل VRLinkPro كمسؤول (Run as Administrator).");
                return;
            }
            if (!enable && _hotspotStartedByUs)
                Log("ℹ️ تنبيه: الهوتسبوت شغّال — إن انقطع بعد التعطيل فأعد تفعيل الفحص.");

            var (code, res) = await RunProcessAsync("netsh.exe", $"wlan set autoconfig enabled={(enable ? "yes" : "no")} interface=\"{iface}\"");
            if (code == 0)
            {
                _wlanInterfaceName = iface;
                _autoConfigDisabledByUs = !enable;
                SaveRecoveryState();
                SetStatus(enable ? "📡 أُعيد تفعيل فحص الواي فاي التلقائي." : "🔇 عُطّل فحص الواي فاي الدوري (يُعاد تلقائياً عند الإغلاق)");
                Log(enable ? $"✅ WLAN AutoConfig=YES ({iface})" : $"✅ عُطّل WLAN AutoConfig على ({iface}).");
            }
            else
            {
                SetStatus("❌ فشل تغيير WLAN AutoConfig");
                Log($"❌ [netsh]: {res}");
            }
        }

        private static NetworkOperatorTetheringManager GetTetheringManager()
        {
            try
            {
                var p = NetworkInformation.GetInternetConnectionProfile();
                if (p != null) return NetworkOperatorTetheringManager.CreateFromConnectionProfile(p);
            }
            catch { }
            try
            {
                foreach (var p in NetworkInformation.GetConnectionProfiles())
                {
                    try
                    {
                        var m = NetworkOperatorTetheringManager.CreateFromConnectionProfile(p);
                        if (m.TetheringOperationalState == TetheringOperationalState.On) return m;
                    }
                    catch { }
                }
            }
            catch { }
            return null;
        }

        private void RefreshHotspotStatus()
        {
            try
            {
                var profile = NetworkInformation.GetInternetConnectionProfile();
                if (profile == null)
                {
                    _wifiInfo.Text = "⚠️ لا يوجد اتصال إنترنت نشط (مطلوب لـ Windows Mobile Hotspot — استخدم الكيبل كبديل بدون إنترنت)";
                    return;
                }
                var mgr = NetworkOperatorTetheringManager.CreateFromConnectionProfile(profile);
                var cfg = mgr.GetCurrentAccessPointConfiguration();
                _lastPassphrase = cfg.Passphrase;
                bool on = mgr.TetheringOperationalState == TetheringOperationalState.On;
                _wifiInfo.Text = on
                    ? $"🟢 Windows Mobile Hotspot شغّال | الشبكة: {cfg.Ssid} | كلمة المرور: •••••• (زر 📋 للنسخ)"
                    : $"⚪ Windows Mobile Hotspot متوقف (الشبكة: {cfg.Ssid})";
            }
            catch { }
        }

        private void CopyPassphrase()
        {
            if (string.IsNullOrEmpty(_lastPassphrase)) { RefreshHotspotStatus(); }
            if (string.IsNullOrEmpty(_lastPassphrase)) { Log("ℹ️ لا توجد كلمة مرور متاحة (لا يوجد اتصال إنترنت نشط لقراءة إعدادات الهوتسبوت)."); return; }
            try { Clipboard.SetText(_lastPassphrase); Log("📋 نُسخت كلمة مرور الهوتسبوت إلى الحافظة."); }
            catch (Exception ex) { Log("⚠️ تعذر النسخ: " + ex.Message); }
        }

        private async Task SetHotspotAsync(bool enable)
        {
            try
            {
                if (enable)
                {
                    var profile = NetworkInformation.GetInternetConnectionProfile();
                    if (profile == null)
                    {
                        SetStatus("❌ [الإنترنت] لا يوجد اتصال إنترنت نشط");
                        Log("❌ [الإنترنت]: Windows Mobile Hotspot يشترط اتصال إنترنت نشط (راوتر 5G قد يكون منقطعاً). البديل بدون إنترنت: زر '🔌 فتح قناة ALVR USB'.");
                        return;
                    }
                    var mgr = NetworkOperatorTetheringManager.CreateFromConnectionProfile(profile);
                    if (mgr.TetheringOperationalState == TetheringOperationalState.On)
                    {
                        Log("ℹ️ الهوتسبوت شغّال أصلاً.");
                        RefreshHotspotStatus();
                        return;
                    }
                    SetStatus("⏳ جاري تشغيل Windows Mobile Hotspot (5GHz)...");
                    var cfg = mgr.GetCurrentAccessPointConfiguration();
                    try
                    {
                        if (cfg.IsBandSupported(TetheringWiFiBand.FiveGigahertz))
                        {
                            cfg.Band = TetheringWiFiBand.FiveGigahertz;
                            await mgr.ConfigureAccessPointAsync(cfg);
                        }
                        else Log("⚠️ كرت الواي فاي لا يدعم 5GHz للهوتسبوت — سيعمل على النطاق المتاح.");
                    }
                    catch (Exception ex) { Log("⚠️ تعذر ضبط نطاق 5GHz: " + ex.Message); }

                    var res = await mgr.StartTetheringAsync();
                    if (res.Status == TetheringOperationStatus.Success)
                    {
                        _hotspotStartedByUs = true;
                        SaveRecoveryState();
                        SetStatus("🟢 شُغّل Windows Mobile Hotspot — اشبك النظارة عليه الآن");
                        Log($"✅ Hotspot شغّال: '{cfg.Ssid}' (كلمة المرور بزر 📋). لا تعطّل فحص Wi-Fi إلا بعد شبك النظارة.");
                    }
                    else
                    {
                        SetStatus($"❌ فشل تشغيل Hotspot ({res.Status})");
                        Log($"❌ [Hotspot]: {res.Status} — تأكد من تفعيل كرت Wi-Fi.");
                    }
                }
                else
                {
                    if (_autoConfigDisabledByUs) await SetWlanAutoConfigAsync(true);

                    var mgr = GetTetheringManager();   // يعمل حتى لو انقطع الإنترنت
                    if (mgr == null) { Log("ℹ️ لا يوجد هوتسبوت شغّال لإيقافه."); _hotspotStartedByUs = false; SaveRecoveryState(); return; }
                    if (mgr.TetheringOperationalState == TetheringOperationalState.On)
                    {
                        var res = await mgr.StopTetheringAsync();
                        SetStatus("⚪ أُوقف Windows Mobile Hotspot.");
                        Log($"🛑 أُوقف Hotspot ({res.Status}).");
                    }
                    _hotspotStartedByUs = false;
                    SaveRecoveryState();
                }
                RefreshHotspotStatus();
            }
            catch (Exception ex)
            {
                SetStatus("❌ خطأ في Hotspot");
                Log("❌ [Hotspot]: " + ex.Message);
            }
        }

        // ---------------------------------------------------------------- إصلاح Steam ومكتبة ألعاب Steam VR المباشرة

        private static string FindSteamDir()
        {
            const string defaultDir = @"C:\Program Files (x86)\Steam";
            if (Directory.Exists(defaultDir)) return defaultDir;
            try
            {
                using var k = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam");
                string regPath = k?.GetValue("SteamPath") as string;
                if (!string.IsNullOrEmpty(regPath))
                {
                    string normalized = regPath.Replace('/', '\\');
                    if (Directory.Exists(normalized)) return normalized;
                }
            }
            catch { }
            return defaultDir;
        }

        private bool IsSteamAttemptingInitStuck()
        {
            try
            {
                string cfgPath = Path.Combine(FindSteamDir(), "config", "config.vdf");
                if (!File.Exists(cfgPath)) return false;
                using var fs = new FileStream(cfgPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var sr = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
                string txt = sr.ReadToEnd();
                return Regex.IsMatch(txt, "\"AttemptingInit\"\\s+\"1\"");
            }
            catch { return false; }
        }

        private bool ResetSteamConfigAttemptingInit(bool logChanges = true)
        {
            try
            {
                if (IsProcessRunning("steam")) return false;
                string cfgPath = Path.Combine(FindSteamDir(), "config", "config.vdf");
                if (!File.Exists(cfgPath)) return false;

                string content = File.ReadAllText(cfgPath);
                var pattern = new Regex("\"AttemptingInit\"\\s+\"1\"");
                if (!pattern.IsMatch(content)) return false;

                string bakPath = cfgPath + ".vrlink.bak";
                if (!File.Exists(bakPath))
                {
                    try { File.Copy(cfgPath, bakPath, false); } catch { }
                }

                string updated = pattern.Replace(content, "\"AttemptingInit\"\t\t\"0\"");
                File.WriteAllText(cfgPath, updated, new UTF8Encoding(false));
                bool verified = !pattern.IsMatch(File.ReadAllText(cfgPath));
                if (!verified)
                {
                    if (logChanges) Log("⚠️ كُتب config.vdf لكن إعادة القراءة ما زالت تُظهر AttemptingInit=\"1\".");
                    return false;
                }
                if (logChanges)
                    Log("🛠️ تم تصفير AttemptingInit (\"1\" → \"0\") في Steam config.vdf بعد التحقق.");
                return true;
            }
            catch (Exception ex)
            {
                if (logChanges) Log("⚠️ تعذر تعديل AttemptingInit في config.vdf: " + ex.Message);
                return false;
            }
        }

        private async Task<bool> EnsureSteamRunningAsync()
        {
            if (IsProcessRunning("steam")) return true;

            ResetSteamConfigAttemptingInit(logChanges: true);

            string steamDir = FindSteamDir();
            string steamExe = Path.Combine(steamDir, "steam.exe");
            if (!File.Exists(steamExe))
            {
                Log($"⚠️ لم يتم العثور على steam.exe في {steamExe}");
                return false;
            }

            try
            {
                Log("🚀 Steam غير شغّال — جاري تشغيل Steam.exe تلقائياً قبل فتح SteamVR...");
                Process.Start(new ProcessStartInfo(steamExe, "-silent")
                {
                    WorkingDirectory = steamDir,
                    UseShellExecute = true
                });

                for (int i = 0; i < 24; i++)
                {
                    await Task.Delay(500);
                    if (IsProcessRunning("steam"))
                    {
                        await Task.Delay(2000);
                        Log("✅ Steam.exe يعمل الآن وجاهز لـ SteamVR.");
                        return true;
                    }
                }
            }
            catch (Exception ex)
            {
                Log("⚠️ تعذر تشغيل Steam.exe تلقائياً: " + ex.Message);
            }
            return IsProcessRunning("steam");
        }

        private async Task RepairAndRefreshSteamAsync()
        {
            if (System.Threading.Interlocked.CompareExchange(ref _lifecycleOpActive, 1, 0) != 0)
            {
                Log("⏳ توجد عملية تشغيل/إصلاح قيد التنفيذ حالياً — انتظر اكتمالها أولاً.");
                return;
            }
            _isBusyOperation = true;
            try
            {
                SetStatus("⏳ جاري إغلاق SteamVR و Steam بلطف لإصلاح التعليق وتصفير AttemptingInit...");
                Log("🔄 بدء إصلاح وإنعاش Steam (إغلاق SteamVR → عزل ALVR → إغلاق Steam → تصفير AttemptingInit → إعادة تشغيل Steam)...");

                await StopExistingVrSessionsAsync();
                if (IsAlvrDriverRegistered())
                {
                    await SetAlvrDriverRegisteredAsync(false, "🛡️ عزل تعريف ALVR أثناء إنعاش Steam.");
                }

                string steamDir = FindSteamDir();
                string steamExe = Path.Combine(steamDir, "steam.exe");

                if (IsProcessRunning("steam"))
                {
                    if (File.Exists(steamExe))
                    {
                        try
                        {
                            Process.Start(new ProcessStartInfo(steamExe, "-shutdown")
                            {
                                WorkingDirectory = steamDir,
                                UseShellExecute = false,
                                CreateNoWindow = true
                            });
                        }
                        catch { }
                    }

                    for (int i = 0; i < 25; i++)
                    {
                        await Task.Delay(400);
                        if (!IsProcessRunning("steam")) break;
                    }

                    if (IsProcessRunning("steam"))
                    {
                        Log("⚠️ Steam لم يغلق خلال 10 ثوانٍ — إغلاق احتياطي...");
                        foreach (var procName in new[] { "steam", "steamwebhelper" })
                        {
                            foreach (var p in Process.GetProcessesByName(procName))
                            {
                                try { p.Kill(); } catch { }
                                finally { p.Dispose(); }
                            }
                        }
                        for (int i = 0; i < 10; i++)
                        {
                            await Task.Delay(250);
                            if (!IsProcessRunning("steam")) break;
                        }
                    }

                    await Task.Delay(500);
                }

                bool wasReset = ResetSteamConfigAttemptingInit(logChanges: true);
                if (!wasReset)
                {
                    Log("ℹ️ Steam config.vdf سليم أصلاً (AttemptingInit = \"0\").");
                }

                bool started = await EnsureSteamRunningAsync();
                _lastShowLaunchWarning = null;
                RefreshSteamVrGamesUi();
                await RefreshHeaderDeviceStatusAsync();
                await WriteLiveConnectionNoteAsync("بعد إصلاح وإنعاش Steam");

                SetStatus(started
                    ? "✅ تم إنعاش Steam وتصفير AttemptingInit — شغّل ألعابك عبر '▶ تشغيل VR مباشر' من مكتبة ألعابي"
                    : "⚠️ تم تصفير الإعدادات لكن لم يبدأ Steam — افتح Steam يدوياً");
            }
            finally
            {
                _isBusyOperation = false;
                System.Threading.Interlocked.Exchange(ref _lifecycleOpActive, 0);
            }
        }

        private string DetectUnresolvedShowLaunchOption()
        {
            try
            {
                var steamProcs = Process.GetProcessesByName("steam");
                if (steamProcs.Length == 0) return null;

                DateTime steamStart = DateTime.MinValue;
                foreach (var p in steamProcs)
                {
                    try
                    {
                        DateTime st = p.StartTime;
                        if (steamStart == DateTime.MinValue || st < steamStart) steamStart = st;
                    }
                    catch { }
                    finally { p.Dispose(); }
                }

                string logPath = Path.Combine(FindSteamDir(), "logs", "console_log.txt");
                if (!File.Exists(logPath)) return null;

                var lines = new List<string>();
                using (var fs = new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    long len = fs.Length;
                    bool seekedMidFile = len > 65536;
                    if (seekedMidFile)
                        fs.Seek(len - 65536, SeekOrigin.Begin);

                    using var sr = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: !seekedMidFile);
                    if (seekedMidFile) sr.ReadLine(); // تجاهل أول سطر مبتور بعد القفز لمنتصف الملف
                    string raw;
                    while ((raw = sr.ReadLine()) != null)
                        lines.Add(raw);
                }

                var pending = new Dictionary<string, string>();
                var actionRegex = new Regex(@"GameAction \[AppID (\d+), ActionID (\d+)\]");
                var tsRegex = new Regex(@"^\[(\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2})\]");

                foreach (var rawLine in lines)
                {
                    string line = rawLine.Trim();
                    if (line.Length == 0) continue;

                    if (steamStart != DateTime.MinValue)
                    {
                        var tm = tsRegex.Match(line);
                        if (!tm.Success) continue;
                        if (!DateTime.TryParseExact(
                            tm.Groups[1].Value,
                            "yyyy-MM-dd HH:mm:ss",
                            System.Globalization.CultureInfo.InvariantCulture,
                            System.Globalization.DateTimeStyles.None,
                            out DateTime lineTime))
                        {
                            continue;
                        }
                        if (lineTime < steamStart.AddSeconds(-5)) continue;
                    }

                    if (!line.Contains("GameAction [AppID ", StringComparison.Ordinal)) continue;
                    var am = actionRegex.Match(line);
                    if (!am.Success) continue;

                    string appId = am.Groups[1].Value;
                    string actionId = am.Groups[2].Value;
                    string key = appId + ":" + actionId;

                    if (line.Contains("waiting for user response to ShowLaunchOption", StringComparison.OrdinalIgnoreCase))
                    {
                        pending[key] = $"AppID {appId} (ActionID {actionId})";
                    }
                    else if (pending.ContainsKey(key))
                    {
                        if (line.Contains("continues with user response", StringComparison.OrdinalIgnoreCase)
                            || line.Contains("Completed", StringComparison.OrdinalIgnoreCase)
                            || line.Contains("Canceled", StringComparison.OrdinalIgnoreCase)
                            || line.Contains("Failed", StringComparison.OrdinalIgnoreCase))
                        {
                            pending.Remove(key);
                        }
                    }
                }

                if (pending.Count == 0) return null;
                return string.Join("، ", pending.Values);
            }
            catch { return null; }
        }

        private List<SteamVrGame> LoadInstalledSteamVrGames()
        {
            var list = new List<SteamVrGame>();
            try
            {
                string manifestPath = Path.Combine(FindSteamDir(), "config", "steamapps.vrmanifest");
                if (!File.Exists(manifestPath)) return list;

                string json = File.ReadAllText(manifestPath);
                JsonNode rootNode = JsonNode.Parse(json, null, JsonDocOpts);
                JsonObject rootObj = rootNode as JsonObject;
                if (rootObj == null) return list;

                JsonArray apps = rootObj["applications"] as JsonArray;
                if (apps == null) return list;

                foreach (JsonNode item in apps)
                {
                    JsonObject obj = item as JsonObject;
                    if (obj == null) continue;

                    string appKey = obj["app_key"]?.ToString() ?? "";
                    if (!appKey.StartsWith("steam.app.", StringComparison.OrdinalIgnoreCase)) continue;
                    string appId = appKey.Substring("steam.app.".Length).Trim();
                    if (string.IsNullOrEmpty(appId)) continue;

                    string name = appKey;
                    JsonObject stringsObj = obj["strings"] as JsonObject;
                    if (stringsObj != null)
                    {
                        JsonObject enObj = stringsObj["en_us"] as JsonObject;
                        if (enObj != null)
                        {
                            string enName = enObj["name"]?.ToString();
                            if (!string.IsNullOrWhiteSpace(enName)) name = enName.Trim();
                        }
                    }

                    string launchUrl = $"steam://launch/{appId}/VR";
                    list.Add(new SteamVrGame(appId, name, launchUrl));
                }
            }
            catch (Exception ex)
            {
                Log("⚠️ تعذر قراءة steamapps.vrmanifest: " + ex.Message);
            }
            return list;
        }

        private void RefreshSteamVrGamesUi()
        {
            if (_steamGamesListPanel == null) return;
            _steamGamesListPanel.Children.Clear();
            var games = LoadInstalledSteamVrGames();
            if (games.Count == 0)
            {
                _steamGamesListPanel.Children.Add(new TextBlock
                {
                    Text = "لم يُعثر على ألعاب Steam VR في steamapps.vrmanifest حالياً.",
                    FontSize = 11.5,
                    Foreground = new SolidColorBrush(Color.FromRgb(100, 116, 139)),
                    Margin = new Thickness(2, 2, 2, 4),
                    TextWrapping = TextWrapping.Wrap
                });
                return;
            }

            foreach (var g in games)
            {
                var gameCopy = g;
                var row = new Border
                {
                    Background = new SolidColorBrush(Color.FromRgb(12, 26, 46)),
                    BorderBrush = new SolidColorBrush(Color.FromRgb(30, 64, 110)),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(8),
                    Padding = new Thickness(12, 8, 12, 8),
                    Margin = new Thickness(0, 0, 0, 6)
                };
                var grid = new Grid();
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var info = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
                info.Children.Add(new TextBlock
                {
                    Text = $"{gameCopy.Name} ({gameCopy.AppId})",
                    FontSize = 13,
                    FontWeight = FontWeights.Bold,
                    Foreground = Brushes.White
                });
                info.Children.Add(new TextBlock
                {
                    Text = gameCopy.LaunchUrl,
                    FontSize = 10.5,
                    Foreground = new SolidColorBrush(Color.FromRgb(125, 211, 252)),
                    TextTrimming = TextTrimming.CharacterEllipsis
                });
                Grid.SetColumn(info, 0);
                grid.Children.Add(info);

                var playDirectBtn = MakeStyledButton("▶ تشغيل VR مباشر", Color.FromRgb(16, 185, 129), Color.FromRgb(52, 211, 153), 32, 11.5, () => LaunchSteamVrGameDirectAsync(gameCopy));
                playDirectBtn.Width = 138;
                playDirectBtn.Margin = new Thickness(8, 0, 0, 0);
                Grid.SetColumn(playDirectBtn, 1);
                grid.Children.Add(playDirectBtn);

                row.Child = grid;
                _steamGamesListPanel.Children.Add(row);
            }
        }

        private async Task LaunchSteamVrGameDirectAsync(SteamVrGame game)
        {
            bool steamOk = await EnsureSteamRunningAsync();
            if (!steamOk)
            {
                SetStatus("❌ تعذر تشغيل Steam.exe");
                return;
            }

            string stuckWarn = DetectUnresolvedShowLaunchOption();
            if (!string.IsNullOrEmpty(stuckWarn) && stuckWarn.Contains($"AppID {game.AppId}", StringComparison.Ordinal))
            {
                Log($"⚠️ تنبيه: [{game.Name}] ({game.AppId}) ما زالت عالقة في نافذة ShowLaunchOption بذاكرة Steam ({stuckWarn}) — إذا لم تبدأ اضغط '🔄 إصلاح وإنعاش Steam' أولاً.");
            }

            if (!IsProcessRunning("vrserver"))
            {
                Log($"ℹ️ SteamVR غير شغّال — جاري تشغيل جلسة VR أولاً قبل فتح [{game.Name}]...");
                await RunMainLaunchAsync();
                for (int i = 0; i < 8; i++)
                {
                    if (IsProcessRunning("vrserver")) break;
                    await Task.Delay(400);
                }
                if (!IsProcessRunning("vrserver"))
                {
                    Log($"⚠️ لم يبدأ SteamVR (vrserver) — أُلغي تشغيل [{game.Name}] مؤقتاً. تأكد من جاهزية جلسة VR ثم أعد المحاولة.");
                    SetStatus($"⚠️ لم يبدأ SteamVR — تحقق من الاتصال قبل تشغيل [{game.Name}]");
                    return;
                }
                await Task.Delay(1500);
            }

            try
            {
                Process.Start(new ProcessStartInfo(game.LaunchUrl) { UseShellExecute = true });
                Log($"🎮 تم إطلاق [{game.Name}] مباشرة عبر {game.LaunchUrl} (يتجاوز نافذة ShowLaunchOption تماماً).");
                SetStatus($"🎮 جاري تشغيل [{game.Name}] مباشرة في وضع VR...");
            }
            catch (Exception ex)
            {
                Log($"❌ تعذر تشغيل [{game.Name}]: " + ex.Message);
                SetStatus($"❌ تعذر تشغيل [{game.Name}]");
            }
        }

        // ---------------------------------------------------------------- مكتبة الألعاب المخصصة (خارج ستيم)

        private void AddCustomGameInteractive()
        {
            var dlg = new Microsoft.Win32.OpenFileDialog
            {
                Title = "اختر ملف تشغيل لعبة VR (.exe)",
                Filter = "Executable Files (*.exe)|*.exe|All Files (*.*)|*.*",
                CheckFileExists = true
            };
            if (dlg.ShowDialog() != true) return;

            string args = _cmbGameArgs.SelectedIndex switch
            {
                1 => "-vr",
                2 => "-vrmode openxr",
                3 => "-vrmode openvr",
                _ => ""
            };
            string name = Path.GetFileNameWithoutExtension(dlg.FileName);
            var added = _customGames.AddGame(name, dlg.FileName, args);
            Log($"🎮 أُضيفت اللعبة [{added.Name}] ومُوزمنت تلقائياً مع مكتبة SteamVR.");
            SetStatus($"✅ أُضيفت [{added.Name}] إلى مكتبة ألعابي و SteamVR");
            RefreshCustomGamesUi();
        }

        private async Task LaunchCustomGameAsync(CustomVrGame game)
        {
            if (!IsProcessRunning("vrserver"))
            {
                Log($"ℹ️ SteamVR غير شغّال — جاري تشغيل جلسة VR أولاً قبل فتح [{game.Name}]...");
                await RunMainLaunchAsync();
                for (int i = 0; i < 8; i++)
                {
                    if (IsProcessRunning("vrserver")) break;
                    await Task.Delay(400);
                }
                if (!IsProcessRunning("vrserver"))
                {
                    Log($"⚠️ لم يبدأ SteamVR (vrserver) — أُلغي تشغيل [{game.Name}] مؤقتاً. تأكد من جاهزية جلسة VR ثم أعد المحاولة.");
                    SetStatus($"⚠️ لم يبدأ SteamVR — تحقق من الاتصال قبل تشغيل [{game.Name}]");
                    return;
                }
                await Task.Delay(1500);
            }
            bool ok = _customGames.LaunchGame(game);
            SetStatus(ok ? $"🎮 تم تشغيل [{game.Name}] في وضع VR" : $"❌ تعذر تشغيل [{game.Name}]");
        }

        private void RefreshCustomGamesUi()
        {
            _gamesListPanel.Children.Clear();
            if (_customGames.Games.Count == 0)
            {
                _gamesListPanel.Children.Add(new TextBlock
                {
                    Text = "لا توجد ألعاب مضافة بعد — اضغط '➕ إضافة لعبة (.exe)' لإضافة أي لعبة ومزامنتها مع SteamVR.",
                    FontSize = 11.5,
                    Foreground = new SolidColorBrush(Color.FromRgb(100, 116, 139)),
                    Margin = new Thickness(2, 4, 2, 4),
                    TextWrapping = TextWrapping.Wrap
                });
                return;
            }

            foreach (var g in _customGames.Games)
            {
                var row = new Border
                {
                    Background = new SolidColorBrush(Color.FromRgb(12, 22, 38)),
                    BorderBrush = new SolidColorBrush(Color.FromRgb(30, 46, 74)),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(8),
                    Padding = new Thickness(12, 8, 12, 8),
                    Margin = new Thickness(0, 0, 0, 6)
                };
                var grid = new Grid();
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var info = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
                info.Children.Add(new TextBlock { Text = g.Name, FontSize = 13, FontWeight = FontWeights.Bold, Foreground = Brushes.White });
                string sub = string.IsNullOrWhiteSpace(g.Arguments) ? g.ExePath : $"{g.Arguments}  •  {g.ExePath}";
                info.Children.Add(new TextBlock { Text = sub, FontSize = 10.5, Foreground = new SolidColorBrush(Color.FromRgb(148, 163, 184)), TextTrimming = TextTrimming.CharacterEllipsis });
                Grid.SetColumn(info, 0);
                grid.Children.Add(info);

                var playGameBtn = MakeStyledButton("▶ تشغيل VR", Color.FromRgb(16, 185, 129), Color.FromRgb(52, 211, 153), 32, 11.5, () => LaunchCustomGameAsync(g));
                playGameBtn.Width = 96;
                playGameBtn.Margin = new Thickness(8, 0, 6, 0);
                Grid.SetColumn(playGameBtn, 1);
                grid.Children.Add(playGameBtn);

                var delBtn = MakeStyledButton("🗑️", Color.FromRgb(185, 28, 28), Color.FromRgb(220, 38, 38), 32, 12, () =>
                {
                    _customGames.RemoveGame(g.Id);
                    Log($"🗑️ أُزيلت اللعبة [{g.Name}] من المكتبة ومن SteamVR.");
                    RefreshCustomGamesUi();
                    return Task.CompletedTask;
                });
                delBtn.Width = 36;
                Grid.SetColumn(delBtn, 2);
                grid.Children.Add(delBtn);

                row.Child = grid;
                _gamesListPanel.Children.Add(row);
            }
        }

        // ---------------------------------------------------------------- مشغّل المقارنة (A/B — المرحلة 1 و 2)

        private void UpdateAbUi(string presetName, string verdict, bool? stable = null)
        {
            if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished) return;
            Dispatcher.Invoke(() =>
            {
                _abPresetNameText.Text = SanitizeSensitiveText($"الإعداد المختبَر: {presetName}");
                _abVerdictText.Text = SanitizeSensitiveText($"الحكم: {verdict}");
                _abVerdictText.Foreground = stable == true
                    ? new SolidColorBrush(Color.FromRgb(52, 211, 153))
                    : stable == false
                        ? new SolidColorBrush(Color.FromRgb(251, 191, 36))
                        : new SolidColorBrush(Color.FromRgb(148, 163, 184));
            });
        }

        private async Task RestoreLastAlvrPresetAsync()
        {
            if (Interlocked.CompareExchange(ref _lifecycleOpActive, 1, 0) != 0)
            {
                Log("ℹ️ توجد عملية تشغيل أو اختبار جارية حالياً — انتظر اكتمالها.");
                return;
            }
            _isBusyOperation = true;
            try
            {
                await StopExistingVrSessionsAsync();
                string sPath = ResolveAlvrSessionPath();
                var (ok, msg) = AlvrBenchmarkRunner.RestoreLastPresetBackup(sPath);
                Log((ok ? "↩️ " : "❌ ") + msg);
                SetStatus(ok ? "↩️ أُرجع آخر إعداد محفوظ (.vrlink-preset.bak) وتم التحقق" : "❌ تعذّر استرجاع النسخة الاحتياطية");
                UpdateAbUi("استعادة (.vrlink-preset.bak)", ok ? "تمت الاستعادة والتحقق ✅" : msg, ok);
                await WriteLiveConnectionNoteAsync("بعد استعادة آخر إعداد A/B");
            }
            finally
            {
                _isBusyOperation = false;
                Interlocked.Exchange(ref _lifecycleOpActive, 0);
            }
        }

        private async Task RunAbPresetTestAsync(AlvrPresets.Preset preset)
        {
            if (Interlocked.CompareExchange(ref _lifecycleOpActive, 1, 0) != 0)
            {
                Log("ℹ️ توجد عملية تشغيل أو اختبار جارية حالياً — انتظر اكتمالها.");
                return;
            }
            _isBusyOperation = true;
            try
            {
                string sPath = ResolveAlvrSessionPath();
                if (string.IsNullOrEmpty(sPath) || !File.Exists(sPath))
                {
                    Log("❌ [A/B]: ملف session.json غير موجود.");
                    UpdateAbUi(preset.Label, "فشل: session.json غير موجود", false);
                    return;
                }

                // 1) إغلاق لطيف لـ ALVR + SteamVR قبل الكتابة على session.json
                SetStatus($"⏳ [A/B {preset.Id}] إغلاق لطيف للجلسة السابقة...");
                UpdateAbUi(preset.Label, "جاري إغلاق الجلسة السابقة وتطبيق الإعداد...", null);
                await StopExistingVrSessionsAsync();

                if (IsProcessRunning("ALVR Dashboard"))
                {
                    Log("❌ [A/B]: ALVR Dashboard ما زال يعمل — لن أكتب على session.json.");
                    UpdateAbUi(preset.Label, "أُلغي: ALVR ما زال مفتوحاً", false);
                    return;
                }

                // 2) تطبيق الإعداد والتحقق الفعلي عبر AlvrPresets.Apply
                var (applyOk, applyMsg, changed) = AlvrPresets.Apply(sPath, preset);
                Log((applyOk ? "✅ [A/B] " : "❌ [A/B] ") + applyMsg);
                if (!applyOk)
                {
                    var (rbOk, rbMsg) = AlvrBenchmarkRunner.RestoreLastPresetBackup(sPath);
                    Log($"↩️ [إرجاع تلقائي] {rbMsg}");
                    UpdateAbUi(preset.Label, "فشل التحقق — أُرجع تلقائياً لآخر إعداد", false);
                    SetStatus("❌ فشل تطبيق الإعداد وأُرجع تلقائياً");
                    return;
                }

                // 3) تسجيل تعريف ALVR وتشغيل ALVR + SteamVR ثم انتظار اتصال النظارة (حتى 45 ثانية)
                bool regOk = await SetAlvrDriverRegisteredAsync(true);
                if (!regOk)
                {
                    AlvrBenchmarkRunner.RestoreLastPresetBackup(sPath);
                    UpdateAbUi(preset.Label, "فشل تسجيل تعريف ALVR — أُرجع تلقائياً", false);
                    return;
                }

                await EnsureSteamRunningAsync();
                LaunchAlvr();
                LaunchSteamVr();

                SetStatus($"⏳ [A/B {preset.Id}] بانتظار اتصال النظارة وبدء البث (البس النظارة الآن)...");
                UpdateAbUi(preset.Label, "بانتظار اتصال النظارة وبدء البث (مهلة 45ث)...", null);

                bool streamingReady = false;
                for (int i = 0; i < 45; i++)
                {
                    await Task.Delay(1000);
                    var snap = _telemetryClient.GetSnapshot();
                    if (snap.Connected && snap.HasStats)
                    {
                        streamingReady = true;
                        break;
                    }
                }

                if (!streamingReady)
                {
                    Log($"⚠️ [A/B {preset.Id}] لم يتصل البث خلال 45 ثانية — إرجاع تلقائي لآخر إعداد محفوظ.");
                    await StopExistingVrSessionsAsync();
                    var (rbOk, rbMsg) = AlvrBenchmarkRunner.RestoreLastPresetBackup(sPath);
                    Log($"↩️ [إرجاع تلقائي] {rbMsg}");
                    UpdateAbUi(preset.Label, "فشل الاتصال (مهلة 45ث) — أُرجع تلقائياً", false);
                    SetStatus("⚠️ فشل اتصال الإعداد الجديد وأُرجع لآخر إعداد");
                    return;
                }

                // 4) قياس 60 ثانية (8082 + nvidia-smi dmon + adb dumpsys wifi بدون IP/SSID)
                SetStatus($"🧪 [A/B {preset.Id}] جاري القياس 60 ثانية — تحرّك داخل النظارة بشكل طبيعي...");
                UpdateAbUi(preset.Label, "جاري القياس الحي (60 ثانية)...", null);

                var res = await AlvrBenchmarkRunner.Run60sAsync(
                    preset,
                    _telemetryClient,
                    _adbExe,
                    _rootDir,
                    msg => SetStatus(msg),
                    CancellationToken.None,
                    60);

                Log($"🧪 [نتيجة A/B: {res.PresetId}] الحكم={res.VerdictAr} | enc={res.EncAvgMs:F1}/{res.EncP95Ms:F1}ms | net={res.NetAvgMs:F1}/{res.NetP95Ms:F1}ms | dec={res.DecAvgMs:F1}/{res.DecP95Ms:F1}ms | q={res.QueueAvgMs:F1}/{res.QueueP95Ms:F1}ms | lost={res.PacketsLostSum} | NVENC={(res.NvencEncAvgPct.HasValue ? res.NvencEncAvgPct.Value.ToString("F1") + "%" : "؟")} | {res.WifiRadioSummary}");
                UpdateAbUi(res.PresetLabel, res.VerdictAr, res.IsStable);
                SetStatus($"🧪 اكتمل اختبار [{res.PresetId}]: {res.VerdictAr}");
                await WriteLiveConnectionNoteAsync($"بعد اختبار A/B ({res.PresetId})");
            }
            catch (Exception ex)
            {
                Log($"❌ [A/B] خطأ غير متوقع: {ex.Message}");
                UpdateAbUi(preset.Label, "خطأ أثناء الاختبار — راجع السجل", false);
            }
            finally
            {
                _isBusyOperation = false;
                Interlocked.Exchange(ref _lifecycleOpActive, 0);
            }
        }

        // ---------------------------------------------------------------- تشغيل البرامج

        private void LaunchAlvr()
        {
            if (!File.Exists(_alvrExe))
            {
                SetStatus("❌ [ALVR] الملف غير موجود");
                Log($"❌ لم يتم العثور على ALVR Dashboard.exe في {_alvrExe}");
                return;
            }
            try
            {
                var psi = new ProcessStartInfo(_alvrExe)
                {
                    WorkingDirectory = _alvrDir,
                    UseShellExecute = false
                };
                string adbDir = File.Exists(_adbExe) ? Path.GetDirectoryName(_adbExe) : null;
                if (!string.IsNullOrEmpty(adbDir))
                {
                    string curPath = Environment.GetEnvironmentVariable("PATH") ?? "";
                    if (!curPath.Contains(adbDir, StringComparison.OrdinalIgnoreCase))
                        psi.Environment["PATH"] = adbDir + ";" + curPath;
                }
                using var p = Process.Start(psi);
                try { if (p != null) p.PriorityClass = ProcessPriorityClass.High; } catch { }
                Log("🚀 فُتح ALVR Dashboard بأولوية High (مع تمرير مسار ADB للاتصال السلكي التلقائي).");
            }
            catch (Exception ex) { Log("❌ فشل فتح ALVR: " + ex.Message); }
        }

        private async Task LaunchSteamVrAsync()
        {
            await EnsureSteamRunningAsync();
            bool useSteamLinkWifi = !_useUsb && _chkUseSteamLink.IsChecked == true;
            _suppressAutoUnregister = true;
            try
            {
                await SetAlvrDriverRegisteredAsync(!useSteamLinkWifi);
                LaunchSteamVr();
                for (int i = 0; i < 10; i++)
                {
                    await Task.Delay(400);
                    if (IsProcessRunning("vrserver")) break;
                }
            }
            finally
            {
                _suppressAutoUnregister = false;
                _wasVrServerRunning = IsProcessRunning("vrserver");
            }
        }

        private void LaunchSteamVr()
        {
            try
            {
                if (!IsProcessRunning("steam"))
                {
                    ResetSteamConfigAttemptingInit(logChanges: true);
                    string steamDir = FindSteamDir();
                    string steamExe = Path.Combine(steamDir, "steam.exe");
                    if (File.Exists(steamExe))
                    {
                        try
                        {
                            Process.Start(new ProcessStartInfo(steamExe, "-silent")
                            {
                                WorkingDirectory = steamDir,
                                UseShellExecute = true
                            });
                            Log("🚀 شُغّل Steam.exe تلقائياً قبل فتح SteamVR.");
                        }
                        catch { }
                    }
                }

                string[] candidates =
                {
                    @"C:\Program Files (x86)\Steam\steamapps\common\SteamVR\bin\win64\vrstartup.exe",
                    @"D:\SteamLibrary\steamapps\common\SteamVR\bin\win64\vrstartup.exe"
                };
                string vrStartup = candidates.FirstOrDefault(File.Exists);
                if (!string.IsNullOrEmpty(vrStartup))
                {
                    var psi = new ProcessStartInfo(vrStartup)
                    {
                        WorkingDirectory = Path.GetDirectoryName(vrStartup),
                        UseShellExecute = false
                    };
                    string adbDir = File.Exists(_adbExe) ? Path.GetDirectoryName(_adbExe) : null;
                    if (!string.IsNullOrEmpty(adbDir))
                    {
                        string curPath = Environment.GetEnvironmentVariable("PATH") ?? "";
                        if (!curPath.Contains(adbDir, StringComparison.OrdinalIgnoreCase))
                            psi.Environment["PATH"] = adbDir + ";" + curPath;
                    }
                    using var vrProc = Process.Start(psi);
                    Log("🎮 شُغّل SteamVR مباشرة عبر vrstartup.exe (مع تمرير مسار ADB إلى vrserver).");
                }
                else
                {
                    Process.Start(new ProcessStartInfo("steam://rungameid/250820") { UseShellExecute = true });
                    Log("🎮 أُرسل أمر تشغيل SteamVR.");
                }
            }
            catch (Exception ex) { Log("❌ فشل تشغيل SteamVR: " + ex.Message); }
        }

        // ---------------------------------------------------------------- واجهة وأدوات

        private static TextBlock MakeSectionLabel(string text) => new TextBlock
        {
            Text = text,
            FontSize = 12.5,
            FontWeight = FontWeights.Bold,
            Foreground = new SolidColorBrush(Color.FromRgb(226, 232, 240)),
            TextWrapping = TextWrapping.Wrap
        };

        private Button MakeButton(string text, Color bg, Func<Task> action)
        {
            var btn = new Button
            {
                Content = text,
                MinHeight = 52,
                Margin = new Thickness(4),
                Background = new SolidColorBrush(bg),
                Foreground = Brushes.White,
                BorderThickness = new Thickness(0),
                FontSize = 12,
                FontWeight = FontWeights.Bold,
                Cursor = System.Windows.Input.Cursors.Hand
            };
            btn.Click += async (_, _) =>
            {
                btn.IsEnabled = false;
                try { await action(); }
                catch (Exception ex) { Log("❌ خطأ غير متوقع: " + ex.Message); SetStatus("❌ خطأ غير متوقع — راجع السجل"); }
                finally { btn.IsEnabled = true; }
            };
            return btn;
        }

        private Button MakeSyncButton(string text, Color bg, Action action)
            => MakeButton(text, bg, () => { action(); return Task.CompletedTask; });

        private void Log(string msg)
        {
            string safeMsg = SanitizeSensitiveText(msg);
            string line = $"[{DateTime.Now:HH:mm:ss}] {safeMsg}";
            try { File.AppendAllText(_logFile, line + Environment.NewLine, new UTF8Encoding(false)); } catch { }
            if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished) return;
            Dispatcher.BeginInvoke(() =>
            {
                _logBox.AppendText(line + "\r\n");
                _logBox.ScrollToEnd();
            });
        }

        private void SetStatus(string msg)
        {
            string safeMsg = SanitizeSensitiveText(msg);
            if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished) return;
            Dispatcher.BeginInvoke(() =>
            {
                _statusBadge.Text = safeMsg;
                _statusBadge.Foreground = new SolidColorBrush(Color.FromRgb(148, 163, 184));
            });
        }

        private static async Task<(int Code, string Output)> RunProcessAsync(string exe, string args, int timeoutMs = 60000)
        {
            try
            {
                var psi = new ProcessStartInfo(exe, args)
                {
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                using var p = Process.Start(psi);
                if (p == null) return (-1, "تعذر تشغيل " + exe);
                var outTask = p.StandardOutput.ReadToEndAsync();
                var errTask = p.StandardError.ReadToEndAsync();
                using var cts = new System.Threading.CancellationTokenSource(timeoutMs);
                try { await p.WaitForExitAsync(cts.Token); }
                catch (OperationCanceledException)
                {
                    try { p.Kill(true); } catch { }
                    return (-2, $"انتهت المهلة ({timeoutMs / 1000}ث): {exe} {args}");
                }
                string so = await outTask;
                string se = await errTask;
                return (p.ExitCode, (so + "\n" + se).Trim());
            }
            catch (Exception ex) { return (-1, ex.Message); }
        }
    }

    internal static class Program
    {
        [STAThread]
        public static void Main()
        {
            using var mutex = new System.Threading.Mutex(true, "VRLinkPro_SingleInstance_Mutex", out bool createdNew);
            if (!createdNew)
            {
                MessageBox.Show("برنامج VR Link Pro مفتوح بالفعل في شريط المهام.", "VR Link Pro", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            var app = new Application();
            app.Run(new MainWindow());
        }
    }
}
