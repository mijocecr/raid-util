using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using RAID_Util.Services;
using RAID_Util.Helpers;

namespace RAID_Util.Views.Tabs;

public partial class StatusView : UserControl
{
    private readonly StatusService _status;
    private CancellationTokenSource? _autoRefreshCts;
    private int _refreshing;

    public StatusView()
    {
        InitializeComponent();
        _status = new StatusService();

        AttachedToVisualTree += OnAttached;
        DetachedFromVisualTree += OnDetached;
    }

    // ============================================================
    // AUTO REFRESH (CORREGIDO)
    // ============================================================
    private void StartAutoRefresh()
    {
        StopAutoRefresh(); // evitar duplicados

        _autoRefreshCts = new CancellationTokenSource();
        var token = _autoRefreshCts.Token;

        Task.Run(async () =>
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    // Toda comprobación visual debe hacerse en UI thread
                    bool isVisible = await Dispatcher.UIThread.InvokeAsync(() => this.IsVisible);

                    // Status solo lee /proc y /sys: no necesita sudo.
                    if (isVisible)
                        await RefreshStatusAsync();
                }
                catch (Exception ex)
                {
                    DebugConsole.WriteLine($"[STATUS] Auto-refresh error: {ex}");
                }

                await Task.Delay(5000, token); // refresco cada 5s
            }
        }, token);
    }

    private void StopAutoRefresh()
    {
        if (_autoRefreshCts != null)
        {
            _autoRefreshCts.Cancel();
            _autoRefreshCts.Dispose();
            _autoRefreshCts = null;
        }
    }

    // ============================================================
    // EVENTOS DE VIDA DEL CONTROL
    // ============================================================
    private async void OnAttached(object? sender, VisualTreeAttachmentEventArgs e)
    {
        await Task.Delay(150); // evitar carrera con MainWindow
        await LoadStatusAsync();

        StartAutoRefresh();
    }

    private void OnDetached(object? sender, VisualTreeAttachmentEventArgs e)
    {
        StopAutoRefresh();
    }

    // ============================================================
    // REFRESH MANUAL
    // ============================================================
    public async Task RefreshStatusAsync()
    {
        // Evita solapar refrescos del timer con el botón manual: sin esto se
        // podían mezclar datos de dos lecturas distintas en la misma pantalla.
        if (Interlocked.CompareExchange(ref _refreshing, 1, 0) != 0)
            return;

        try
        {
            await LoadStatusAsync();
        }
        finally
        {
            Volatile.Write(ref _refreshing, 0);
        }
    }

    private async void OnRefreshClick(object? sender, RoutedEventArgs e)
    {
        if (!BtnRefresh.IsEnabled)
            return;

        var original = BtnRefresh.Content;
        BtnRefresh.IsEnabled = false;
        BtnRefresh.Content = "Refreshing...";

        try
        {
            await RefreshStatusAsync();
        }
        finally
        {
            BtnRefresh.Content = original;
            BtnRefresh.IsEnabled = true;
        }
    }

    // ============================================================
    // CARGA PRINCIPAL
    // ============================================================
    private async Task LoadStatusAsync()
    {
        var swTotal = Stopwatch.StartNew();

        try
        {
            // Una sola lectura coherente de mdstat/sysfs (incluido el muestreo
            // de CPU de 1 s), fuera del hilo UI.
            var report = await _status.GetReportAsync();

            await Dispatcher.UIThread.InvokeAsync(() => ApplyReport(report));
        }
        catch (Exception ex)
        {
            DebugConsole.WriteLine($"[STATUS] ERROR: {ex}");
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                TxtOverallRaidHealth.Text = $"Error: {ex.Message}";
                RaidHealthCard.Background = this.FindResource("RaidCriticalBrush") as IBrush;
                TxtOverallRaidHealth.Foreground = Brushes.IndianRed;
            });
        }

        swTotal.Stop();
        DebugConsole.WriteLine($"[STATUS] REFRESH END ({swTotal.ElapsedMilliseconds} ms)");
    }

    private void ApplyReport(StatusReport report)
    {
        UpdateRaidHealthUI(report.RaidHealth);

        TxtArraysSummary.Text = report.ArraysSummary;
        TxtDisksSummary.Text = report.DisksSummary;
        TxtRebuildSummary.Text = report.OperationsSummary;

        ListArraysAtRisk.ItemsSource = report.ArraysAtRisk;
        ListDiskAlerts.ItemsSource = report.DiskAlerts;
        ListOperations.ItemsSource = report.Operations;
        ListRecentEvents.ItemsSource = report.RecentEvents;

        TxtNoArraysAtRisk.IsVisible = report.ArraysAtRisk.Count == 0;
        TxtNoDiskAlerts.IsVisible = report.DiskAlerts.Count == 0;
        TxtNoOperations.IsVisible = report.Operations.Count == 0;
        TxtNoRecentEvents.IsVisible = report.RecentEvents.Count == 0;

        // Las etiquetas de la izquierda ya dicen "Uptime:", "CPU Usage:", etc.
        TxtSystemUptime.Text = report.Uptime;
        TxtSystemCpu.Text = $"{report.Cpu}%";
        TxtSystemRam.Text = $"{report.Memory}%";
        // DriveInfo("/") mide la raíz, no /home.
        TxtSystemDisk.Text = $"{report.DiskFree} GB free";
    }

    // ============================================================
    // RAID HEALTH UI
    // ============================================================
    private void UpdateRaidHealthUI(string state)
    {
        switch (state)
        {
            case "Healthy":
                RaidHealthCard.Background = this.FindResource("RaidHealthyBrush") as IBrush;
                TxtOverallRaidHealth.Foreground = Brushes.LimeGreen;
                TxtOverallRaidHealth.Text = "Healthy";
                break;

            case "Warning":
                RaidHealthCard.Background = this.FindResource("RaidWarningBrush") as IBrush;
                TxtOverallRaidHealth.Foreground = Brushes.Gold;
                TxtOverallRaidHealth.Text = "Warning";
                break;

            case "Critical":
                RaidHealthCard.Background = this.FindResource("RaidCriticalBrush") as IBrush;
                TxtOverallRaidHealth.Foreground = Brushes.IndianRed;
                TxtOverallRaidHealth.Text = "Critical";
                break;

            case "No RAID Detected":
                RaidHealthCard.Background = this.FindResource("RaidUnknownBrush") as IBrush;
                TxtOverallRaidHealth.Foreground = Brushes.Gray;
                TxtOverallRaidHealth.Text = "No RAID detected";
                break;

            default:
                RaidHealthCard.Background = this.FindResource("RaidUnknownBrush") as IBrush;
                TxtOverallRaidHealth.Foreground = Brushes.Gray;
                TxtOverallRaidHealth.Text = "Unknown";
                break;
        }

        EnsureTransitions();
    }

    private void EnsureTransitions()
    {
        if (TxtOverallRaidHealth.Transitions != null)
            return;

        TxtOverallRaidHealth.Transitions = new Transitions
        {
            new BrushTransition
            {
                Property = TextBlock.ForegroundProperty,
                Duration = TimeSpan.FromMilliseconds(250)
            }
        };
    }
}
