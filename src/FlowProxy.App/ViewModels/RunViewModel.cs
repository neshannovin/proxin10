using System.Collections.ObjectModel;
using System.Text;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FlowProxy.App.Services;
using FlowProxy.Core.Config;
using FlowProxy.Core.Data;
using FlowProxy.Core.Events;
using FlowProxy.Core.Flow;
using FlowProxy.Core.Models;
using FlowProxy.Core.Runner;

namespace FlowProxy.App.ViewModels;

/// <summary>
/// ViewModel for the streamlined Run Dashboard: enter target URL, watch the visible browser live, and copy diagnostic logs.
/// </summary>
public sealed partial class RunViewModel : ObservableObject
{
    private readonly Db _db;
    private readonly AppSettings _settings;
    private readonly Orchestrator _orchestrator;
    private readonly EventBus _eventBus;
    private readonly ToastService _toastService;
    private CancellationTokenSource? _runCts;

    [ObservableProperty]
    private string _targetUrl = string.Empty;

    [ObservableProperty]
    private bool _showBrowser = true;

    [ObservableProperty]
    private FlowTemplate? _selectedFlow;

    [ObservableProperty]
    private int _proxyCount = 10;

    [ObservableProperty]
    private int _concurrency = 2;

    [ObservableProperty]
    private EngineKind _selectedEngine = EngineKind.B;

    [ObservableProperty]
    private double _behaviourIntensity = 1.0;

    [ObservableProperty]
    private bool _isRunning;

    [ObservableProperty]
    private bool _isPaused;

    [ObservableProperty]
    private int _completedCount;

    [ObservableProperty]
    private int _totalCount;

    [ObservableProperty]
    private int _succeededCount;

    [ObservableProperty]
    private int _failedCount;

    [ObservableProperty]
    private int _activeWorkers;

    [ObservableProperty]
    private int _readyProxiesCount;

    [ObservableProperty]
    private double _progressPercent;

    [ObservableProperty]
    private string _liveLogText = string.Empty;

    [ObservableProperty]
    private string _statusMessage = "آدرس سایت را وارد کنید و روی «شروع اجرا» کلیک کنید (مرورگر به‌صورت زنده نمایش داده می‌شود)";

    private readonly List<string> _logBuffer = [];

    /// <summary>Available flows.</summary>
    public ObservableCollection<FlowTemplate> Flows { get; } = [];

    /// <summary>Available engines.</summary>
    public IReadOnlyList<EngineKind> AvailableEngines { get; } = Enum.GetValues<EngineKind>();

    /// <summary>Initializes a new <see cref="RunViewModel"/>.</summary>
    public RunViewModel(Db db, AppSettings settings, Orchestrator orchestrator, EventBus eventBus, ToastService toastService)
    {
        _db = db;
        _settings = settings;
        _orchestrator = orchestrator;
        _eventBus = eventBus;
        _toastService = toastService;
        _showBrowser = !settings.Headless;

        _eventBus.Subscribe<LogMessageEvent>(ev =>
        {
            Application.Current?.Dispatcher.BeginInvoke(() =>
            {
                _logBuffer.Add($"[{ev.Timestamp:HH:mm:ss}] [{ev.Level}] {ev.Message}");
                if (_logBuffer.Count > 150)
                {
                    _logBuffer.RemoveAt(0);
                }
                LiveLogText = string.Join(Environment.NewLine, _logBuffer);
            });
        });

        _eventBus.Subscribe<PoolUpdatedEvent>(ev =>
        {
            Application.Current?.Dispatcher.BeginInvoke(() =>
            {
                if (ev.ReadyCount > 0)
                {
                    ReadyProxiesCount = ev.ReadyCount;
                }
            });
        });

        _eventBus.Subscribe<RunProgressEvent>(ev =>
        {
            Application.Current?.Dispatcher.BeginInvoke(() =>
            {
                CompletedCount = ev.Completed;
                TotalCount = ev.Total;
                SucceededCount = ev.Succeeded;
                FailedCount = ev.Failed;
                ActiveWorkers = ev.ActiveWorkers;
                ProgressPercent = ev.Total > 0 ? (double)ev.Completed / ev.Total * 100.0 : 0;
            });
        });

        _eventBus.Subscribe<RunCompletedEvent>(ev =>
        {
            _toastService.Notify("اجرای جریان پایان یافت", $"موفق: {ev.Succeeded} | ناموفق: {ev.Failed}");
        });

        _eventBus.Subscribe<PoolCollapsedEvent>(ev =>
        {
            _toastService.Notify("هشدار کاهش استخر پروکسی", $"تعداد پروکسی آماده ({ev.ReadyCount}) کمتر از آستانه ({ev.Threshold}) است.");
        });
    }

    partial void OnShowBrowserChanged(bool value)
    {
        _settings.Headless = !value;
        _settings.Save();
    }

    /// <summary>Loads available flows and ready proxy count from SQLite.</summary>
    [RelayCommand]
    public async Task LoadFlowsAsync()
    {
        List<FlowTemplate> list = await _db.GetFlowsAsync();
        Flows.Clear();
        foreach (FlowTemplate f in list)
        {
            Flows.Add(f);
        }
        SelectedFlow ??= Flows.FirstOrDefault();

        List<ProxyEntry> ready = await _db.GetProxiesAsync(ProxyState.Ready, 50000);
        ReadyProxiesCount = ready.Count;
    }

    /// <summary>Copies the live log and recent run results directly to the Windows Clipboard.</summary>
    [RelayCommand]
    public async Task CopyLogsAsync()
    {
        var sb = new StringBuilder();
        sb.AppendLine("=== FLOWPROXY LIVE RUN LOG ===");
        sb.AppendLine($"TargetUrl: {TargetUrl} | ShowBrowser: {ShowBrowser} | ReadyProxies: {ReadyProxiesCount}");
        sb.AppendLine(LiveLogText);
        sb.AppendLine();
        sb.AppendLine("=== RECENT RUN RESULTS ===");
        try
        {
            List<RunResult> recent = await _db.GetResultsAsync(null, 25);
            foreach (RunResult r in recent)
            {
                sb.AppendLine($"Run={r.RunId} | Proxy={r.ProxyUri} | Stage={r.StageReached} | Status={r.Status} | Error={r.ErrorClass} | Duration={r.DurationMs}ms | Detail={r.ErrorMessage}");
            }
        }
        catch
        {
            // Ignore
        }

        try
        {
            Clipboard.SetText(sb.ToString());
            StatusMessage = "لاگ کامل در کلیپ‌بورد کپی شد (با Ctrl+V ارسال کنید).";
        }
        catch (Exception ex)
        {
            StatusMessage = $"خطا در کپی: {ex.Message}";
        }
    }

    /// <summary>Starts batch execution using the entered TargetUrl and built-in 2-stage preset.</summary>
    [RelayCommand]
    public async Task StartAsync()
    {
        if (IsRunning)
        {
            return;
        }

        string url = NormalizeUrl(TargetUrl);
        if (string.IsNullOrWhiteSpace(url))
        {
            StatusMessage = "لطفاً آدرس سایت هدف (URL) را وارد کنید.";
            return;
        }

        _settings.Headless = !ShowBrowser;
        _settings.Save();

        List<ProxyEntry> readyNow = await _db.GetProxiesAsync(ProxyState.Ready, 50000);
        ReadyProxiesCount = readyNow.Count;
        if (readyNow.Count == 0)
        {
            StatusMessage = "هیچ پروکسی آماده (Ready) وجود ندارد! ابتدا در بخش «استخر پروکسی» دکمه «دریافت و تست خودکار» را بزنید.";
            return;
        }

        FlowTemplate flowToRun = BuildDefaultTwoStageFlow(url, SelectedEngine);

        IsRunning = true;
        IsPaused = false;
        CompletedCount = 0;
        SucceededCount = 0;
        FailedCount = 0;
        ProgressPercent = 0;
        TotalCount = ProxyCount;
        StatusMessage = $"در حال اجرا روی {url} (مرحله ۱: I'm a human ← ۵ تا ۷ ثانیه ← مرحله ۲: Get Link)...";
        _runCts = new CancellationTokenSource();

        try
        {
            RunSession session = await Task.Run(() =>
                _orchestrator.RunBatchAsync(flowToRun, ProxyCount, Concurrency, SelectedEngine, BehaviourIntensity, _runCts.Token));
            StatusMessage = $"اجرا پایان یافت ({session.Status}) — موفق: {SucceededCount} | ناموفق: {FailedCount}";
        }
        catch (OperationCanceledException)
        {
            StatusMessage = "اجرا توسط کاربر لغو شد.";
        }
        catch (Exception ex)
        {
            StatusMessage = $"خطا: {ex.Message}";
        }
        finally
        {
            IsRunning = false;
            IsPaused = false;
        }
    }

    /// <summary>Builds the default 2-stage flow for any user-supplied target URL.</summary>
    public static FlowTemplate BuildDefaultTwoStageFlow(string targetUrl, EngineKind engine) => new()
    {
        Version = 1,
        Name = "جریان پیش‌فرض ۲ مرحله‌ای",
        Engine = engine == EngineKind.A ? "A" : "B",
        Stages =
        [
            new FlowStage
            {
                Url = targetUrl,
                RelativeToPrevious = false,
                MinWaitMs = 1200,
                MaxWaitMs = 2500,
                TimeoutMs = 35_000,
                PreScroll = new PreScrollConfig { Enabled = true, MinMoves = 1, MaxMoves = 2 },
                Steps =
                [
                    new FlowStep
                    {
                        Type = "click",
                        Selectors =
                        [
                            "#btn-main",
                            "button.btn.btn-main",
                            "//*[@id=\"btn-main\"]",
                            "/html/body/section/div/div/div/div/div/form/div/button",
                            "role=button[name=\"I'm a human\"]",
                            "text=I'm a human"
                        ],
                        Optional = false
                    }
                ],
                OnFail = "abort",
                Enabled = true
            },
            new FlowStage
            {
                Url = string.Empty,
                RelativeToPrevious = true,
                MinWaitMs = 5000,
                MaxWaitMs = 7000,
                TimeoutMs = 35_000,
                PreScroll = new PreScrollConfig { Enabled = true, MinMoves = 1, MaxMoves = 2 },
                Steps =
                [
                    new FlowStep
                    {
                        Type = "click",
                        Selectors =
                        [
                            "role=button[name=\"Get Link\"]",
                            "#btn-main",
                            "button.btn.btn-main",
                            "//*[@id=\"btn-main\"]",
                            "/html/body/section/div/div/div/div/div/form/button",
                            "text=Get Link"
                        ],
                        Optional = false
                    }
                ],
                OnFail = "abort",
                Enabled = true
            }
        ]
    };

    private static string NormalizeUrl(string raw)
    {
        string t = raw.Trim();
        if (string.IsNullOrEmpty(t))
        {
            return string.Empty;
        }
        if (!t.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !t.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            return "https://" + t;
        }
        return t;
    }

    /// <summary>Toggles pause/resume on the orchestrator.</summary>
    [RelayCommand]
    public void TogglePause()
    {
        if (!IsRunning)
        {
            return;
        }

        if (IsPaused)
        {
            _orchestrator.Resume();
            IsPaused = false;
            StatusMessage = "در حال ادامه اجرا...";
        }
        else
        {
            _orchestrator.Pause();
            IsPaused = true;
            StatusMessage = "متوقف شده (مکث)";
        }
    }

    /// <summary>Cancels the running batch gracefully.</summary>
    [RelayCommand]
    public void Cancel()
    {
        _orchestrator.Resume();
        _runCts?.Cancel();
        StatusMessage = "در حال لغو...";
    }
}
