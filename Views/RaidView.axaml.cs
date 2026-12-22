using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using RAID_Util.Core;
using RAID_Util.Helpers;
using RAID_Util.Models;
using RAID_Util.Services;

namespace RAID_Util.Views;

public partial class RaidView : UserControl
{
    private static readonly Thickness DiskCardPadding = new(4);
    private static readonly Thickness DiskCardMargin = new(0, 0, 5, 6);
    private static readonly CornerRadius DiskCardRadius = new(7);
  
    private static readonly Thickness CardPadding = new(7, 6, 5, 6);
    private static readonly Thickness CardMargin = new(0, 0, 5, 4);
    private static readonly CornerRadius CardRadius = new(7);
    
    private static readonly CornerRadius GlowRadius = new(10);

    private readonly Dictionary<string, Border> _progressBars = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, TextBlock> _progressLabels = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Border> _arrayCardBorders = new(StringComparer.OrdinalIgnoreCase);
    private CancellationTokenSource? _progressCts;

    private static readonly Dictionary<string, IImage> _iconCache = new();

    private List<RaidArrayInfo> _arrays = new();
    private RaidArrayInfo? _selectedArray;

    // Firma de cada array detenido para avisar solo cuando cambie de verdad
    // (por ejemplo, cuando desaparece un disco entre refrescos).
    private readonly Dictionary<string, string> _knownStoppedArrayStates =
        new(StringComparer.OrdinalIgnoreCase);

    private bool _monitorBlinkState;
    private DispatcherTimer? _monitorBlinkTimer;
    private string? _monitoringArrayName;
    private Border? _monitoringBorder;

    private bool _isBuildingUI;

    public RaidView()
    {
        InitializeComponent();

        BtnCreateArray.Click += OnCreateArrayClicked;
        BtnDeleteArray.Click += OnDeleteArrayClicked;
        BtnRefreshArrays.Click += OnRefreshArraysClicked;
        BtnConfigArrays.Click += OnConfigArraysClicked;
        BtnAssembleArrays.Click += OnAssembleArraysClicked;
        BtnInitialize.Click += OnInitializeClicked;

        AttachedToVisualTree += OnAttached;
        DetachedFromVisualTree += OnDetached;

        SyncSelectionButtons();
    }

    public bool IsFakeMode => false; // Cambiar esto a false antes de publicar

    private void SyncSelectionButtons()
    {
        // Un array detenido no existe como /dev/mdX todavía: delete/config/initialize
        // fallarían. Debe ensamblarse primero (botón Assemble).
        var hasActiveSelection = _selectedArray != null && !_selectedArray.IsStopped;
        BtnDeleteArray.IsEnabled = hasActiveSelection;
        BtnConfigArrays.IsEnabled = hasActiveSelection;
        BtnInitialize.IsEnabled = hasActiveSelection;
    }

    private void SelectArray(RaidArrayInfo? array, bool toggleMonitoringIfAlreadySelected = false)
    {
        if (array != null && _selectedArray == array && toggleMonitoringIfAlreadySelected)
        {
            array.IsExpanded = !array.IsExpanded;
            if (array.IsExpanded)
            {
                NotificadorLinux.Enviar($"Monitorizing: {array.Name}\n Started");
                if (_arrayCardBorders.TryGetValue(array.Name, out var b))
                    StartMonitoringArray(array, b);
            }
            else
            {
                StopMonitoringArray();
                NotificadorLinux.Enviar($"Monitorizing: {array.Name}\n Stopped");
            }
        }
        else if (array != null && !array.IsExpanded)
        {
            array.IsExpanded = true;
            NotificadorLinux.Enviar($"Monitorizing: {array.Name}\n Started");
            if (_arrayCardBorders.TryGetValue(array.Name, out var b))
                StartMonitoringArray(array, b);
        }

        _selectedArray = array;

        foreach (var item in _arrays)
            item.IsSelected = item == _selectedArray;

        SyncSelectionButtons();
        BuildDetailPanel(_selectedArray);
    }

    // ----------------- ESTADO DE ARRAYS -----------------

    public void SetArrays(List<RaidArrayInfo> arrays)
    {
        var expanded = _arrays
            .Where(a => a.IsExpanded)
            .Select(a => a.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var selectedName = _selectedArray?.Name
            ?? _arrays.Where(a => a.IsSelected).Select(a => a.Name).FirstOrDefault();

        var monitoring = _monitoringArrayName;

        _arrays = arrays ?? new List<RaidArrayInfo>();

        foreach (var a in _arrays)
        {
            a.IsExpanded = expanded.Contains(a.Name);

            if (monitoring != null &&
                a.Name.Equals(monitoring, StringComparison.OrdinalIgnoreCase))
            {
                _monitoringArrayName = a.Name;
            }

            if (!Enum.IsDefined(typeof(RaidArrayState), a.State))
                a.State = RaidArrayState.Unknown;

            a.StateIcon = string.IsNullOrWhiteSpace(a.StateIcon)
                ? GetStateIcon(a.State)
                : a.StateIcon;

            a.Level = string.IsNullOrWhiteSpace(a.Level) ? "N/A" : a.Level;
            a.TotalSize = string.IsNullOrWhiteSpace(a.TotalSize) ? "Unknown" : a.TotalSize;
            a.UsableSize = string.IsNullOrWhiteSpace(a.UsableSize) ? a.TotalSize : a.UsableSize;
            a.ParitySize = string.IsNullOrWhiteSpace(a.ParitySize) ? "N/A" : a.ParitySize;
            a.Path = string.IsNullOrWhiteSpace(a.Path) ? "/dev/unknown" : a.Path;
            a.Uptime = string.IsNullOrWhiteSpace(a.Uptime) ? "Unknown" : a.Uptime;

            if (a.Disks == null)
                a.Disks = new List<RaidDiskInfo>();

            foreach (var d in a.Disks)
            {
                d.Model = string.IsNullOrWhiteSpace(d.Model) ? "Unknown" : d.Model;
                d.Serial = string.IsNullOrWhiteSpace(d.Serial) ? "Unknown" : d.Serial;
                d.Size = string.IsNullOrWhiteSpace(d.Size) ? "Unknown" : d.Size;

                if (string.IsNullOrWhiteSpace(d.Icon) || !d.Icon.Contains("avares://"))
                    d.Icon = "avares://RAID-Util/Assets/Icons/disk-hdd.png";
            }

            a.DiskSummary = a.IsStopped
                ? $"{a.Disks.Count}/{Math.Max(a.ExpectedDeviceCount, a.Disks.Count)} disks" +
                  (a.MissingDeviceCount > 0 ? $" • {a.MissingDeviceCount} missing" : "")
                : $"{a.Disks.Count}× Disk";

            if (a.RebuildProgress < 0 || a.RebuildProgress > 100)
                a.RebuildProgress = 0;

            if (string.IsNullOrWhiteSpace(a.RebuildETA))
                a.RebuildETA = "N/A";
        }

        _selectedArray = _arrays.FirstOrDefault(a =>
            selectedName != null && a.Name.Equals(selectedName, StringComparison.OrdinalIgnoreCase))
            ?? _arrays.FirstOrDefault();

        if (_selectedArray != null)
            _selectedArray.IsSelected = true;

        SyncSelectionButtons();
    }

    // ----------------- UI PRINCIPAL -----------------

    private void BuildUI()
    {
        if (_isBuildingUI)
            return;

        _isBuildingUI = true;

        if (ListArrays == null || DetailPanel == null)
        {
            _isBuildingUI = false;
            Dispatcher.UIThread.Post(BuildUI);
            return;
        }

        ListArrays.Children.Clear();
        DetailPanel.Children.Clear();
        _progressBars.Clear();
        _progressLabels.Clear();
        _arrayCardBorders.Clear();

        if (_arrays == null || _arrays.Count == 0)
        {
            DetailPanel.Children.Add(new TextBlock
            {
                Text = "No RAID arrays available.",
                FontSize = 15,
                Foreground = (IBrush)Application.Current!.FindResource("BMWTextDimBrush")!,
                Margin = new Thickness(4)
            });
            _isBuildingUI = false;
            return;
        }

        foreach (var array in _arrays)
        {
            array.Disks = array.Disks?
                .Where(d => !string.IsNullOrWhiteSpace(d.ArrayName))
                .ToList() ?? new List<RaidDiskInfo>();

            var card = BuildArrayCard(array);
            ListArrays.Children.Add(card);
        }

        if (_selectedArray == null)
            _selectedArray = _arrays.First();

        if (_selectedArray.IsExpanded &&
            _arrayCardBorders.TryGetValue(_selectedArray.Name, out var activeBorder))
        {
            StartMonitoringArray(_selectedArray, activeBorder);
        }

        BuildDetailPanel(_selectedArray);

        _isBuildingUI = false;
    }

    private Color GetArrayGlowColor(RaidArrayInfo array)
    {
        var isDark = Application.Current!.ActualThemeVariant == ThemeVariant.Dark;

        if (array.IsIncomplete)
            return isDark ? Color.Parse("#D32F2F") : Color.Parse("#B71C1C");

        return array.State switch
        {
            RaidArrayState.Clean or RaidArrayState.Active =>
                isDark ? Color.Parse("#1C69D4") : Color.Parse("#0A4FB3"),

            RaidArrayState.Degraded or RaidArrayState.Rebuilding or RaidArrayState.Resync =>
                isDark ? Color.Parse("#F2C94C") : Color.Parse("#D9B03F"),

            RaidArrayState.ReadOnly =>
                isDark ? Color.Parse("#A7C7FF") : Color.Parse("#7AA8FF"),

            RaidArrayState.Failed =>
                isDark ? Color.Parse("#D32F2F") : Color.Parse("#B71C1C"),

            RaidArrayState.Inactive =>
                isDark ? Color.Parse("#A7C7FF") : Color.Parse("#7AA8FF"),

            _ =>
                isDark ? Color.Parse("#F2C94C") : Color.Parse("#D9B03F")
        };
    }

    private string GetOperationLabel(RaidArrayInfo array)
    {
        if (!string.IsNullOrWhiteSpace(array.OperationLabel))
            return array.OperationLabel;

        if (array.RebuildProgress > 0 && array.RebuildProgress < 100)
            return "Syncing";

        return "";
    }

    private Color GetOperationColor(RaidArrayInfo array)
    {
        var isDark = Application.Current!.ActualThemeVariant == ThemeVariant.Dark;
        var operation = array.Operation?.ToLowerInvariant() ?? "";

        if (operation == "reshape" || array.State == RaidArrayState.Reshaping)
            return isDark ? Color.Parse("#53B1FD") : Color.Parse("#1570EF");

        if (operation == "recovery" || array.State == RaidArrayState.Recovering)
            return isDark ? Color.Parse("#F2C94C") : Color.Parse("#D9B03F");

        if (operation is "check" or "verify")
            return isDark ? Color.Parse("#2ED3B7") : Color.Parse("#0E9384");

        if (operation == "repair")
            return isDark ? Color.Parse("#F79009") : Color.Parse("#DC6803");

        return isDark ? Color.Parse("#1C69D4") : Color.Parse("#0A4FB3");
    }

    private static string BuildProgressText(RaidArrayInfo array)
    {
        var label = array.OperationLabel;
        if (string.IsNullOrWhiteSpace(label))
            label = "Syncing";

        if (array.RebuildProgress <= 0)
            return $"{label}: starting...";

        var text = $"{label}: {ProgressFormat.Percent(array.RebuildProgress)}";

        if (!string.IsNullOrWhiteSpace(array.RebuildETA) &&
            !array.RebuildETA.Equals("N/A", StringComparison.OrdinalIgnoreCase))
            text += $" • ETA {array.RebuildETA}";

        if (!string.IsNullOrWhiteSpace(array.RebuildSpeed) &&
            !array.RebuildSpeed.Equals("N/A", StringComparison.OrdinalIgnoreCase))
            text += $" • {array.RebuildSpeed}";

        return text;
    }

    private Border BuildArrayCard(RaidArrayInfo array)
    {
        var safeName = array.Name ?? "Unknown";
        var safeLevel = array.Level ?? "N/A";
        var safeState = Enum.IsDefined(typeof(RaidArrayState), array.State)
            ? array.State.ToString()
            : "Unknown";
        var safeDisks = array.Disks ?? new List<RaidDiskInfo>();
        var isSelected = _selectedArray == array;

        var statusDot = BuildArrayStatusDot(array);

        var textBrush = (IBrush)Application.Current!.FindResource("BMWTextBrush")!;
        var dimBrush = (IBrush)Application.Current!.FindResource("BMWTextDimBrush")!;
        var accentBrush = (IBrush)Application.Current!.FindResource("BMWAccentBrush")!;

        var titleText = new TextBlock
        {
            Text = safeName.ToUpperInvariant(),
            FontSize = 14,
            FontWeight = FontWeight.Bold,
            Foreground = textBrush,
            TextTrimming = TextTrimming.CharacterEllipsis
        };

        var levelText = new TextBlock
        {
            Text = safeLevel.ToUpperInvariant(),
            FontSize = 10,
            FontWeight = FontWeight.SemiBold,
            Foreground = accentBrush,
            TextTrimming = TextTrimming.CharacterEllipsis
        };

        var metaText = new TextBlock
        {
            Text = array.IsStopped
                ? (array.MissingDeviceCount > 0
                    ? $"{safeDisks.Count}/{array.ExpectedDeviceCount} disks • {array.MissingDeviceCount} missing"
                    : $"{safeDisks.Count} disks • Stopped")
                : $"{safeDisks.Count} disks • {safeState}",
            FontSize = 10,
            Foreground = array.IsIncomplete
                ? (IBrush)Application.Current!.FindResource("BMWHealthCriticalBrush")!
                : dimBrush,
            TextWrapping = TextWrapping.Wrap
        };

        var btnMore = new Button
        {
            Content = "More",
            Classes = { "MoreButton" },
            MinWidth = 0,
            HorizontalAlignment = HorizontalAlignment.Left,
            Padding = new Thickness(6, 1),
            Margin = new Thickness(0, 3, 0, 0),
            FontSize = 10,
            VerticalContentAlignment = VerticalAlignment.Center,
            HorizontalContentAlignment = HorizontalAlignment.Center
        };

        btnMore.Click += (_, _) =>
        {
            SelectArray(array);

            var menu = BuildArrayMenu(array);
            menu.PlacementTarget = btnMore;
            menu.Open(btnMore);
        };

        if (safeName.Equals("md127", StringComparison.OrdinalIgnoreCase) && array.PersistMount == false)
            btnMore.IsEnabled = false;

        var centerStack = new StackPanel
        {
            Spacing = 1,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { titleText, levelText, metaText, btnMore }
        };

        var grid = new Grid
        {
            ColumnDefinitions =
            {
                new ColumnDefinition(GridLength.Star),
                new ColumnDefinition(GridLength.Auto)
            },
            ColumnSpacing = 6,
            VerticalAlignment = VerticalAlignment.Center
        };

        grid.Children.Add(centerStack);
        Grid.SetColumn(centerStack, 0);

        statusDot.HorizontalAlignment = HorizontalAlignment.Right;
        statusDot.VerticalAlignment = VerticalAlignment.Top;
        statusDot.Margin = new Thickness(0, 2, 0, 0);
        grid.Children.Add(statusDot);
        Grid.SetColumn(statusDot, 1);

        var glowColor = GetArrayGlowColor(array);
        var baseSurface = (IBrush)Application.Current!.FindResource("BMWSurfaceElevatedBrush")!;
        var borderDefault = (IBrush)Application.Current!.FindResource("BMWBorderBrush")!;

        var cardBorder = new Border
        {
            Background = isSelected
                ? new SolidColorBrush(glowColor) { Opacity = 0.14 }
                : baseSurface,
            BorderBrush = isSelected ? accentBrush : borderDefault,
            BorderThickness = new Thickness(isSelected ? 1.5 : 1),
            CornerRadius = CardRadius,
            Margin = CardMargin,
            Cursor = new Cursor(StandardCursorType.Hand),
            Padding = CardPadding,
            Child = grid
        };

        _arrayCardBorders[safeName] = cardBorder;
        AnimateArrayGlow(cardBorder);

        cardBorder.PointerPressed += (_, e) =>
        {
            if (e.Source is Button)
                return;

            SelectArray(array, toggleMonitoringIfAlreadySelected: _selectedArray == array);
            BuildUI();
        };

        return cardBorder;
    }
   
   
    private Border BuildArrayStatusDot(RaidArrayInfo array)
    {
        Color color = array.IsIncomplete
            ? Color.FromRgb(220, 0, 0)
            : array.State switch
            {
                RaidArrayState.Clean or RaidArrayState.Active => Color.FromRgb(0, 200, 0),
                RaidArrayState.ReadOnly => Color.FromRgb(0, 150, 255),
                RaidArrayState.Rebuilding or RaidArrayState.Resync or
                RaidArrayState.Reshaping or RaidArrayState.Recovering => Color.FromRgb(255, 200, 0),
                RaidArrayState.Degraded => Color.FromRgb(255, 165, 0),
                RaidArrayState.Failed => Color.FromRgb(220, 0, 0),
                RaidArrayState.Inactive => Color.FromRgb(120, 144, 156),
                _ => Color.FromRgb(90, 90, 90)
            };

        var glow = new Border
        {
            Width = 24,
            Height = 24,
            CornerRadius = new CornerRadius(12),
            Background = new SolidColorBrush(color) { Opacity = 0.35 },
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };

        var dot = new Border
        {
            Width = 13,
            Height = 13,
            CornerRadius = new CornerRadius(6.5),
            Background = new SolidColorBrush(color),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };

        var container = new Grid
        {
            Width = 24,
            Height = 24
        };

        container.Children.Add(glow);
        container.Children.Add(dot);

        Dispatcher.UIThread.Post(() =>
        {
            if (array.IsIncomplete)
            {
                AnimateSOS(glow);
                return;
            }

            if (array.State == RaidArrayState.Failed)
            {
                AnimateSOS(glow);
                return;
            }

            if (array.State == RaidArrayState.Degraded)
            {
                AnimateWarning(glow);
                return;
            }

            if (array.State is RaidArrayState.Rebuilding or RaidArrayState.Resync or
                RaidArrayState.Reshaping or RaidArrayState.Recovering ||
                IsArrayInOperation(array))
            {
                AnimateRebuild(glow);
            }
        });

        return new Border
        {
            Child = container,
            Background = Brushes.Transparent,
            VerticalAlignment = VerticalAlignment.Center
        };
    }
    
    
    

    private async void OnAdoptRequested(RaidArrayInfo array)
    {
        try
        {
            var service = RaidService.Instance;

            string newName = service.GetNextFreeMdName();

            var devices = array.Disks
                .Where(d => !string.IsNullOrWhiteSpace(d.Name))
                .Select(d => "/dev/" + d.Name)
                .ToList();

            if (devices.Count == 0)
            {
                NotificadorLinux.Enviar("No valid devices found for adoption.");
                return;
            }

            bool ok = await service.AdoptArrayAsync(
                currentName: array.Name,
                newName: newName,
                devices: devices
            );

            if (ok)
            {
                NotificadorLinux.Enviar($"Array adopted as {newName}");
                await LoadRaidAsync();
            }
            else
            {
                NotificadorLinux.Enviar("Adoption failed. Array is not in a safe state.");
            }
        }
        catch (Exception ex)
        {
            NotificadorLinux.Enviar($"Error adopting array: {ex.Message}");
        }
    }

    private void StartProgressAutoRefresh()
    {
        StopProgressAutoRefresh();

        _progressCts = new CancellationTokenSource();
        var token = _progressCts.Token;

        RaidStateService.Instance.StateChanged += OnRaidStateChanged;

        Task.Run(async () =>
        {
            var hadOperation = false;

            while (!token.IsCancellationRequested)
            {
                var hasOperation = false;

                try
                {
                    hasOperation = RaidStateService.HasActiveOperations();

                    if (Credentials.AllowRaidCalls && (hasOperation || hadOperation))
                        await RaidStateService.Instance.RefreshAsync(includeDisks: false)
                            .ConfigureAwait(false);

                    hadOperation = hasOperation;
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (Exception ex)
                {
                    LogService.Debug($"[RAIDVIEW] Progress poll failed: {ex.Message}");
                }

                try
                {
                    var delay = hasOperation
                        ? TimeSpan.FromSeconds(2)
                        : TimeSpan.FromSeconds(5);

                    await Task.Delay(delay, token).ConfigureAwait(false);
                }
                catch
                {
                    return;
                }
            }
        }, token);
    }

    private void StopProgressAutoRefresh()
    {
        if (_progressCts != null)
        {
            RaidStateService.Instance.StateChanged -= OnRaidStateChanged;

            _progressCts.Cancel();
            _progressCts.Dispose();
            _progressCts = null;
        }
    }

    private static bool IsArrayInOperation(RaidArrayInfo array) =>
        array.IsOperationActive ||
        (array.RebuildProgress > 0 && array.RebuildProgress < 100);

    private async void OnRaidStateChanged()
    {
        if (VisualRoot == null)
            return;

        var stateService = RaidStateService.Instance;
        var finished = false;

        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            foreach (var updated in stateService.Arrays)
            {
                var local = _arrays.FirstOrDefault(a =>
                    a.Name.Equals(updated.Name, StringComparison.OrdinalIgnoreCase));

                if (local == null)
                    continue;

                var wasActive = IsArrayInOperation(local);

                local.RebuildProgress = updated.RebuildProgress;
                local.RebuildETA = updated.RebuildETA;
                local.RebuildSpeed = updated.RebuildSpeed;
                local.Operation = updated.Operation;
                local.OperationCompletedBlocks = updated.OperationCompletedBlocks;
                local.OperationTotalBlocks = updated.OperationTotalBlocks;
                local.State = updated.State;

                UpdateArrayCardProgress(local);

                if (wasActive && !IsArrayInOperation(local))
                    finished = true;
            }
        });

        if (finished)
            await RefreshArraysQuietAsync();
    }

    private async Task RefreshArraysQuietAsync()
    {
        try
        {
            var arrays = await Task.Run(() => RaidService.Instance.GetArraysAsync(includeStopped: true));
            if (arrays is null)
                return;

            var persisted = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
            foreach (var arr in arrays)
                persisted[arr.Name] = await RaidService.Instance.IsPersistedAsync(arr);

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (arrays.Count == 0 && _arrays.Count > 0)
                    return;

                foreach (var arr in arrays)
                    arr.PersistMount = persisted.TryGetValue(arr.Name, out var p) && p;

                SetArrays(arrays);
                BuildUI();
            });
        }
        catch (Exception ex)
        {
            LogService.Debug($"[RAIDVIEW] Quiet refresh failed: {ex.Message}");
        }
    }

    private void UpdateArrayCardProgress(RaidArrayInfo array)
    {
        if (array is null)
            return;

        var key = array.Name;
        var active = array.IsOperationActive ||
                     (array.RebuildProgress > 0 && array.RebuildProgress < 100);

        if (!active)
        {
            if (_progressLabels.Remove(key, out var oldLabel))
                oldLabel.Text = "";

            if (_progressBars.Remove(key, out var oldFill) &&
                oldFill.Parent is Border oldBar)
                oldBar.IsVisible = false;

            return;
        }

        if (!_progressLabels.TryGetValue(key, out var progressText) ||
            !_progressBars.TryGetValue(key, out var barFill))
        {
            if (_selectedArray == array)
                BuildDetailPanel(array);
            return;
        }

        var color = GetOperationColor(array);
        var barContainer = barFill.Parent as Border;

        progressText.Text = BuildProgressText(array);
        progressText.Foreground = new SolidColorBrush(color);

        barFill.Background = new SolidColorBrush(color);
        barFill.IsVisible = array.RebuildProgress > 0;

        var pct = Math.Clamp(array.RebuildProgress, 0, 100) / 100.0;
        barFill.Width = Math.Max(0, (barContainer?.Bounds.Width ?? 0) * pct);

        if (barContainer != null)
        {
            barContainer.Background = new SolidColorBrush(color, 0.18);
            barContainer.IsVisible = true;
        }
    }

    private void AnimateArrayGlow(Border glowBorder)
    {
        var animation = new Animation
        {
            Duration = TimeSpan.FromSeconds(1.2),
            IterationCount = IterationCount.Infinite,
            Easing = new SineEaseInOut()
        };

        animation.Children.Add(new KeyFrame
        {
            Cue = new Cue(0),
            Setters = { new Setter(Border.OpacityProperty, 0.90) }
        });

        animation.Children.Add(new KeyFrame
        {
            Cue = new Cue(0.5),
            Setters = { new Setter(Border.OpacityProperty, 0.70) }
        });

        animation.Children.Add(new KeyFrame
        {
            Cue = new Cue(1),
            Setters = { new Setter(Border.OpacityProperty, 0.90) }
        });

        animation.RunAsync(glowBorder);
    }

    private void ClearOtherSelections(RaidArrayInfo selected)
    {
        foreach (var arr in _arrays)
            if (arr != selected)
                arr.IsSelected = false;

        SyncSelectionButtons();
    }

    private void BuildDetailPanel(RaidArrayInfo? array)
    {
        if (DetailPanel == null)
            return;

        DetailPanel.Children.Clear();
        _progressBars.Clear();
        _progressLabels.Clear();

        var textBrush = (IBrush)Application.Current!.FindResource("BMWTextBrush")!;
        var dimBrush = (IBrush)Application.Current!.FindResource("BMWTextDimBrush")!;
        var accentBrush = (IBrush)Application.Current!.FindResource("BMWAccentBrush")!;

        if (array == null)
        {
            DetailPanel.Children.Add(new TextBlock
            {
                Text = "Select an array on the left to inspect its disks.",
                TextWrapping = TextWrapping.Wrap,
                FontSize = 13,
                Foreground = dimBrush
            });
            return;
        }

        var safeName = array.Name ?? "Unknown";
        var safeLevel = array.Level ?? "N/A";
        var safeState = Enum.IsDefined(typeof(RaidArrayState), array.State)
            ? array.State.ToString()
            : "Unknown";
        var safeTotalSize = array.TotalSize ?? "Unknown";
        var safePath = array.Path ?? "/dev/unknown";
        var safeParity = array.ParitySize ?? "N/A";
        var safeDisks = array.Disks ?? new List<RaidDiskInfo>();
        var activeCount = safeDisks.Count(d => d.RaidMembership == RaidMembership.Active);
        var faultyCount = safeDisks.Count(d => d.RaidMembership == RaidMembership.Faulty);

        DetailPanel.Children.Add(new TextBlock
        {
            Text = safeName.ToUpperInvariant(),
            FontSize = 18,
            FontWeight = FontWeight.Bold,
            Foreground = textBrush,
            HorizontalAlignment = HorizontalAlignment.Center,
            TextAlignment = TextAlignment.Center
        });

        if (array.IsStopped)
        {
            var diskLine = $"{safeLevel} • STOPPED • {safeDisks.Count}/{array.ExpectedDeviceCount} disks";
            if (array.MissingDeviceCount > 0)
                diskLine += $" • {array.MissingDeviceCount} missing";

            DetailPanel.Children.Add(new TextBlock
            {
                Text = diskLine,
                FontSize = 12,
                Foreground = array.IsIncomplete
                    ? (IBrush)Application.Current!.FindResource("BMWHealthCriticalBrush")!
                    : accentBrush,
                TextWrapping = TextWrapping.Wrap,
                HorizontalAlignment = HorizontalAlignment.Center,
                TextAlignment = TextAlignment.Center
            });
        }
        else
        {
            DetailPanel.Children.Add(new TextBlock
            {
                Text = $"{safeLevel} • {safeState} • {safeDisks.Count} disks ({activeCount} OK, {faultyCount} Faulty)",
                FontSize = 12,
                Foreground = accentBrush,
                TextWrapping = TextWrapping.Wrap,
                HorizontalAlignment = HorizontalAlignment.Center,
                TextAlignment = TextAlignment.Center
            });
        }

        DetailPanel.Children.Add(new TextBlock
        {
            Text = $"Size: {safeTotalSize} • Parity: {safeParity} • Persist: {(array.PersistMount ? "YES" : "NO")}",
            FontSize = 11,
            Foreground = dimBrush,
            TextWrapping = TextWrapping.Wrap,
            HorizontalAlignment = HorizontalAlignment.Center,
            TextAlignment = TextAlignment.Center
        });

        if (array.IsStopped)
        {
            var warningBrush = (IBrush)Application.Current!.FindResource(
                array.IsIncomplete ? "BMWHealthCriticalBrush" : "BMWHealthWarningBrush")!;

            var message = array.IsIncomplete
                ? $"{array.MissingDeviceCount} of {array.ExpectedDeviceCount} member disks are missing. " +
                  "Connect the missing disk(s) before assembling. Starting the array with missing " +
                  "disks can leave it degraded or fail."
                : $"All {array.ExpectedDeviceCount} member disks were detected. " +
                  "Use \"Assemble\" to start the array again.";

            var missingSlots = array.ArrayStateMap
                .Select((slot, index) => (slot, index))
                .Where(x => x.slot is '.' or '_')
                .Select(x => (x.index + 1).ToString())
                .ToList();

            if (missingSlots.Count > 0)
                message += $"\nMissing slots: {string.Join(", ", missingSlots)} (1-based).";

            DetailPanel.Children.Add(new Border
            {
                Background = new SolidColorBrush(((ISolidColorBrush)warningBrush).Color, 0.14),
                BorderBrush = warningBrush,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(10, 7),
                Margin = new Thickness(0, 4, 0, 2),
                Child = new TextBlock
                {
                    Text = (array.IsIncomplete ? "⚠ INCOMPLETE ARRAY\n" : "ARRAY STOPPED\n") + message,
                    FontSize = 12,
                    FontWeight = FontWeight.SemiBold,
                    Foreground = warningBrush,
                    TextWrapping = TextWrapping.Wrap
                }
            });
        }

        if (safeName.Equals("md127", StringComparison.OrdinalIgnoreCase) && array.PersistMount == false)
        {
            var adoptButton = new Button
            {
                Content = "Adopt Raid Array",
                HorizontalAlignment = HorizontalAlignment.Center,
                Padding = new Thickness(10, 4),
                FontSize = 12,
                Classes = { "ActionButton" }
            };
            adoptButton.Click += (_, _) => OnAdoptRequested(array);
            DetailPanel.Children.Add(adoptButton);
        }

        var opLabel = GetOperationLabel(array);
        var hasOperation = array.IsOperationActive ||
                           (array.RebuildProgress > 0 && array.RebuildProgress < 100);

        if (hasOperation)
        {
            var opColor = GetOperationColor(array);

            var opText = new TextBlock
            {
                Text = BuildProgressText(array),
                FontSize = 12,
                FontWeight = FontWeight.SemiBold,
                Foreground = new SolidColorBrush(opColor),
                Margin = new Thickness(0, 2, 0, 0)
            };

            var barContainer = new Border
            {
                Background = new SolidColorBrush(opColor, 0.18),
                Height = 10,
                CornerRadius = new CornerRadius(5),
                ClipToBounds = true
            };

            var barFill = new Border
            {
                Background = new SolidColorBrush(opColor),
                HorizontalAlignment = HorizontalAlignment.Left,
                Height = 10,
                CornerRadius = new CornerRadius(5),
                IsVisible = array.RebuildProgress > 0
            };

            void RefreshBarWidth()
            {
                var pct = Math.Clamp(array.RebuildProgress, 0, 100) / 100.0;
                barFill.Width = Math.Max(0, barContainer.Bounds.Width * pct);
            }

            barContainer.AttachedToVisualTree += (_, _) => RefreshBarWidth();
            barContainer.SizeChanged += (_, _) => RefreshBarWidth();
            barContainer.Child = barFill;

            DetailPanel.Children.Add(opText);
            DetailPanel.Children.Add(barContainer);

            _progressBars[safeName] = barFill;
            _progressLabels[safeName] = opText;
        }
        else if (!string.IsNullOrWhiteSpace(opLabel))
        {
            DetailPanel.Children.Add(new TextBlock
            {
                Text = opLabel,
                FontSize = 12,
                Foreground = dimBrush
            });
        }

        if (!array.IsStopped)
            DetailPanel.Children.Add(BuildMountOptions(array));

        foreach (var disk in safeDisks)
            DetailPanel.Children.Add(BuildDiskCard(array, disk));
    }

   private Control BuildMountOptions(RaidArrayInfo array)
    {
        // Lectura de config y /proc/mounts: rápidas pero se ejecutan al
        // construir el panel; se mantienen aquí solo como fallback. El estado
        // fresco se recalcula en el click handler mediante UiOffload.
        var cfg = ArrayConfigService.Load(array.BaseName);
        var mountPoint = MountOptionsService.EffectiveArrayMountPoint(array.Name, cfg.MountPoint);

        var isMounted = MountService.IsMounted(mountPoint);

        var panel = new StackPanel
        {
            Spacing = 4,
            Margin = new Thickness(0, 2, 0, 4)
        };
        
        panel.Children.Add(new TextBlock
        {
            Text = $"Mount Path: {mountPoint}",
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
            HorizontalAlignment = HorizontalAlignment.Center,
            TextAlignment = TextAlignment.Center,
            Foreground = (IBrush)Application.Current!.FindResource("BMWTextDimBrush")!
        });

        var buttonsRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Center
        };

        var btnMount = new Button
        {
            Content = isMounted ? "Unmount" : "Mount",
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            Classes = { "PrimaryButton" },
            Padding = new Thickness(8, 3),
            FontSize = 12,
            MinWidth = 76
        };

        btnMount.Click += async (_, _) =>
        {
            try
            {
                bool mounted;
                using (LoadingService.Show(isMounted ? "Unmounting..." : "Mounting...", this.GetVisualRoot() as Window))
                {
                    mounted = await UiOffload.RunAsync(() => MountService.IsMounted(mountPoint));
                    if (mounted)
                    {
                        await UiOffload.RunAsync(() => MountService.Unmount(mountPoint));
                    }
                    else
                    {
                        var ok = await UiOffload.RunAsync(() => MountService.Mount(array.Path, mountPoint, cfg));
                        if (!ok)
                        {
                            await ShowInfo("Error", $"Could not mount {array.Path} at {mountPoint}.");
                            return;
                        }
                    }
                }

                BuildDetailPanel(array);
            }
            catch (Exception ex)
            {
                NotificadorLinux.Enviar($"Mount error:\n{ex.Message}", 6000, "critical");
                await ShowInfo("Error", $"Mount operation failed:\n{ex.Message}");
            }
        };

        var btnOpen = new Button
        {
            Content = "Open",
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            Classes = { "SecondaryButton" },
            Padding = new Thickness(8, 3),
            FontSize = 12,
            MinWidth = 68,
            IsEnabled = isMounted
        };

        btnOpen.Click += (_, _) =>
        {
            if (MountService.IsMounted(mountPoint))
                DesktopHelper.OpenPath(mountPoint);
        };

        buttonsRow.Children.Add(btnMount);
        buttonsRow.Children.Add(btnOpen);

        panel.Children.Add(buttonsRow);

      

        return panel;
    }
    
   private Border BuildDiskCard(RaidArrayInfo array, RaidDiskInfo disk)
    {
        var icon = LoadImage(disk.Icon, 56);
        icon.Margin = new Thickness(0, 0, 4, 0);
        icon.VerticalAlignment = VerticalAlignment.Center;

        var textBrush = (IBrush)Application.Current!.FindResource("BMWTextBrush")!;
        var dimBrush = (IBrush)Application.Current!.FindResource("BMWTextDimBrush")!;

        var name = new TextBlock
        {
            Text = disk.Name,
            FontSize = 15,
            FontWeight = FontWeight.SemiBold,
            Foreground = textBrush,
            TextTrimming = TextTrimming.CharacterEllipsis
        };

        var smart = new TextBlock
        {
            Text = $"SMART: {disk.State}",
            FontSize = 12,
            Foreground = dimBrush,
            TextTrimming = TextTrimming.CharacterEllipsis
        };

        var capacity = new TextBlock
        {
            Text = $"Capacity: {disk.Size}",
            FontSize = 12,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Foreground = dimBrush
        };

        var role = new TextBlock
        {
            Text = $"Role: {disk.RaidMembership}",
            FontSize = 12,
            Foreground = dimBrush,
            TextTrimming = TextTrimming.CharacterEllipsis
        };

        var textStack = new StackPanel
        {
            Spacing = 1,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { name, smart, capacity, role }
        };

        var model = new TextBlock
        {
            Text = $"{disk.Model}",
            TextAlignment = TextAlignment.Center,
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Foreground = dimBrush
        };

        var statusDot = BuildStatusDot(disk);
        statusDot.HorizontalAlignment = HorizontalAlignment.Center;

        var manageButton = new Button
        {
            Content = "More",
            Padding = new Thickness(7, 2),
            FontSize = 11,
            MinWidth = 0,
            HorizontalAlignment = HorizontalAlignment.Center,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            Classes = { "IconButton" }
        };

        var menu = BuildDiskMenu(array, disk);

        manageButton.Click += (_, _) =>
        {
            menu.PlacementTarget = manageButton;
            menu.Open(manageButton);
        };

        // Botón More arriba del indicador de estado
        var rightStack = new StackPanel
        {
            Spacing = 4,
            Margin = new Thickness(8, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            Children = { manageButton, statusDot }
        };

        var grid = new Grid
        {
            ColumnDefinitions =
            {
                new ColumnDefinition(GridLength.Auto),
                new ColumnDefinition(GridLength.Star),
                new ColumnDefinition(GridLength.Auto)
            },
            RowDefinitions =
            {
                new RowDefinition(GridLength.Auto),
                new RowDefinition(GridLength.Auto)
            },
            VerticalAlignment = VerticalAlignment.Center
        };

        grid.Children.Add(icon);
        Grid.SetColumn(icon, 0);

        grid.Children.Add(textStack);
        Grid.SetColumn(textStack, 1);

        grid.Children.Add(rightStack);
        Grid.SetColumn(rightStack, 2);

        grid.Children.Add(model);
        Grid.SetRow(model, 1);
        Grid.SetColumnSpan(model, 3);

        return new Border
        {
            Background = (IBrush)Application.Current!.FindResource("BMWSurfaceElevatedBrush")!,
            BorderBrush = (IBrush)Application.Current!.FindResource("BMWBorderBrush")!,
            BorderThickness = new Thickness(1),
            CornerRadius = DiskCardRadius,
            Padding = DiskCardPadding,
            Margin = DiskCardMargin,
            Child = grid
        };
    }
    

    private ContextMenu BuildArrayMenu(RaidArrayInfo array)
    {
        var menu = new ContextMenu();

        void Add(string header, string tag)
        {
            var item = new MenuItem { Header = header, Tag = tag };
            // El handler captura el array concreto, no _selectedArray: el menú
            // sigue apuntando al mismo array aunque cambie la selección.
            item.Click += async (_, _) => await OnMoreMenuClick(array, tag);
            menu.Items.Add(item);
        }

        // Un array detenido solo se puede ensamblar (si está completo) o ver.
        if (array.IsStopped)
        {
            Add(array.IsIncomplete
                    ? "Assemble this array (incomplete)"
                    : "Assemble this array",
                "assemble");
            Add("Details", "details");
            return menu;
        }

        // Resync, check, repair y gestión de miembros requieren redundancia.
        if (array.SupportsCheck)
        {
            Add("Start resync", "resync");
            Add("Force check", "check");
            Add("Force repair", "repair");
            Add("Add disk to array", "add_disk");
        }

        if (ArrayOperationsService.CanExpand(array))
            Add("Reshape Array (Expand)", "reshape");

        Add("Stop array", "stop");
        Add("Details", "details");
        Add(array.PersistMount
                ? "Remove persistent mount"
                : "Persist mount",
            "toggle_persist");

        return menu;
    }

    private ContextMenu BuildDiskMenu(RaidArrayInfo array, RaidDiskInfo disk)
    {
        var menu = new ContextMenu();

        menu.Items.Add(new MenuItem { Header = "SMART Info", Tag = "smart" });

        // Un array detenido no se puede modificar con mdadm hasta ensamblarlo.
        if (array.IsStopped)
        {
            AttachMenuHandlers(menu, array, disk);
            return menu;
        }

        if (array.IsRaid0 || array.IsLinear)
        {
            AttachMenuHandlers(menu, array, disk);
            return menu;
        }

        if (array.SupportsFaultyMark &&
            disk.RaidMembership is RaidMembership.Active or RaidMembership.Spare)
        {
            menu.Items.Add(new MenuItem { Header = "Mark as Faulty", Tag = "faulty" });
        }

        if (array.SupportsSpare &&
            disk.RaidMembership == RaidMembership.Active)
        {
            menu.Items.Add(new MenuItem { Header = "Set as Spare", Tag = "spare" });
        }

        if (array.SupportsSpare &&
            disk.RaidMembership == RaidMembership.Spare)
        {
            menu.Items.Add(new MenuItem { Header = "Convert Spare to Active", Tag = "convert_spare" });
        }

        if (array.SupportsRecovery &&
            disk.RaidMembership == RaidMembership.Faulty)
        {
            menu.Items.Add(new MenuItem { Header = "Recover Faulty Disk", Tag = "recover_faulty" });
        }

        if (array.SupportsDiskRemoval &&
            disk.RaidMembership != RaidMembership.None)
        {
            menu.Items.Add(new MenuItem { Header = "Remove from Array", Tag = "remove" });
        }

        AttachMenuHandlers(menu, array, disk);
        return menu;
    }

    private void AttachMenuHandlers(ContextMenu menu, RaidArrayInfo array, RaidDiskInfo disk)
    {
        foreach (var item in menu.Items.OfType<MenuItem>())
            item.Click += async (_, _) => await OnDiskMenuClick(array, disk, item.Tag?.ToString());
    }

    private Border BuildStatusDot(RaidDiskInfo disk)
    {
        Color color = disk.RaidMembership switch
        {
            RaidMembership.Active => Color.FromRgb(0, 200, 0),
            RaidMembership.Spare => Color.FromRgb(0, 150, 255),
            RaidMembership.Rebuilding => Color.FromRgb(255, 200, 0),
            RaidMembership.Syncing => Color.FromRgb(255, 200, 0),
            RaidMembership.Faulty => Color.FromRgb(220, 0, 0),
            _ => Color.FromRgb(90, 90, 90)
        };

        var glow = new Border
        {
            Width = 28,
            Height = 28,
            CornerRadius = new CornerRadius(14),
            Background = new SolidColorBrush(color) { Opacity = 0.35 },
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };

        var dot = new Border
        {
            Width = 16,
            Height = 16,
            CornerRadius = new CornerRadius(8),
            Background = new SolidColorBrush(color),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };

        var container = new Grid
        {
            Width = 28,
            Height = 28
        };

        container.Children.Add(glow);
        container.Children.Add(dot);

        Dispatcher.UIThread.Post(() =>
        {
            string state = disk.State?.ToLowerInvariant() ?? "unknown";

            if (state == "warning")
            {
                AnimateWarning(glow);
                return;
            }

            if (state == "faulty")
            {
                AnimateSOS(glow);
                return;
            }

            if (disk.RaidMembership == RaidMembership.Rebuilding ||
                disk.RaidMembership == RaidMembership.Syncing)
            {
                AnimateRebuild(glow);
                return;
            }
        });

        return new Border
        {
            Child = container,
            Background = Brushes.Transparent
        };
    }

    private async Task OnDiskMenuClick(RaidArrayInfo array, RaidDiskInfo disk, string? action)
    {
        var service = RaidService.Instance;

        try
        {
            switch (action)
            {
                case "smart":
                {
                    var device = InputValidation.NormalizeDevicePath(disk.Name);
                    var result = await ShellHelper.RunRootAsync(
                        ToolLocator.ResolveOrThrow("smartctl"),
                        new[] { "-a", device },
                        timeout: TimeSpan.FromSeconds(30));

                    var info = result.Stdout + "\n" + result.Stderr;

                    var dlg = new ConsoleDialog($"SMART — {disk.Name}", info);
                    var owner = this.GetVisualRoot() as Window;

                    await dlg.ShowDialog(owner ?? new Window());
                    break;
                }

                case "faulty":
                {
                    var op = await ArrayOperationsService.MarkFaultyAsync(array, disk.Name);
                    await ShowInfo(op.Success ? "Disk marked faulty" : "Disk action failed", op.Message);
                    await LoadRaidAsync();
                    break;
                }

                case "spare":
                {
                    var op = await ArrayOperationsService.SetSpareAsync(array, disk.Name);
                    await ShowInfo(op.Success ? "Disk set as spare" : "Disk action failed", op.Message);
                    await LoadRaidAsync();
                    break;
                }

                case "remove":
                {
                    await RemoveDiskFromArrayUI(array, disk.Name);
                    break;
                }

                case "convert_spare":
                {
                    int active = array.Disks.Count(d => d.RaidMembership == RaidMembership.Active);
                    int newCount = active + 1;

                    bool confirm = await ShowConfirm(
                        "Convert Spare to Active",
                        $"Convert {disk.Name} from spare to active?\n" +
                        $"This will increase RAID devices from {active} to {newCount}.");

                    if (!confirm)
                        return;

                    OperationResult op;
                    using (LoadingService.Show("Converting spare to active...", this.GetVisualRoot() as Window))
                    {
                        op = await ArrayOperationsService.ActivateSpareAsync(array, newCount);
                    }

                    await ShowInfo(op.Success ? "Done" : "Disk action failed", op.Message);
                    await LoadRaidAsync();
                    break;
                }

                case "recover_faulty":
                {
                    var op = await ArrayOperationsService.RecoverFaultyAsync(array, disk.Name);
                    await ShowInfo(op.Success ? "Disk recovered" : "Disk recovery failed", op.Message);
                    await LoadRaidAsync();
                    break;
                }
            }
        }
        catch (Exception ex)
        {
            NotificadorLinux.Enviar($"Disk action error:\n{ex.Message}", 6000, "critical");
            await ShowInfo("Error", $"Disk action failed:\n{ex.Message}");
        }
    }

    private void StartMonitoringArray(RaidArrayInfo array, Border cardBorder)
    {
        StopMonitoringArray();

        _monitoringArrayName = array.Name;
        _monitoringBorder = cardBorder;

        var cfg = ArrayConfigService.Load(array.BaseName);

        RaidAlertService.StartMonitoring(array.Name, cfg, msg =>
        {
            NotificadorLinux.Enviar(msg, 6000, "critical");
        });

        _monitorBlinkTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(1000)
        };

        _monitorBlinkTimer.Tick += (_, _) =>
        {
            if (_monitoringBorder == null)
                return;

            _monitorBlinkState = !_monitorBlinkState;
            _monitoringBorder.BorderBrush = _monitorBlinkState ? Brushes.Orange : Brushes.Transparent;
            _monitoringBorder.BorderThickness = new Thickness(3);
        };

        _monitorBlinkTimer.Start();
    }

    private void StopMonitoringArray()
    {
        RaidAlertService.StopMonitoring();

        if (_monitorBlinkTimer != null)
        {
            _monitorBlinkTimer.Stop();
            _monitorBlinkTimer = null;
        }

        if (_monitoringBorder != null)
        {
            _monitoringBorder.BorderBrush = Brushes.Transparent;
            _monitoringBorder.BorderThickness = new Thickness(0);
        }

        _monitoringBorder = null;
        _monitoringArrayName = null;
    }

    private void AnimateWarning(Border glow)
    {
        var animation = new Animation
        {
            Duration = TimeSpan.FromSeconds(1),
            IterationCount = IterationCount.Infinite,
            Easing = new SineEaseInOut()
        };

        animation.Children.Add(new KeyFrame
        {
            Cue = new Cue(0),
            Setters = { new Setter(Border.OpacityProperty, 0.35) }
        });

        animation.Children.Add(new KeyFrame
        {
            Cue = new Cue(0.5),
            Setters = { new Setter(Border.OpacityProperty, 0.15) }
        });

        animation.Children.Add(new KeyFrame
        {
            Cue = new Cue(1),
            Setters = { new Setter(Border.OpacityProperty, 0.35) }
        });

        animation.RunAsync(glow);
    }

    private void AnimateRebuild(Border glow)
    {
        var animation = new Animation
        {
            Duration = TimeSpan.FromSeconds(0.8),
            IterationCount = IterationCount.Infinite,
            Easing = new SineEaseInOut()
        };

        animation.Children.Add(new KeyFrame
        {
            Cue = new Cue(0),
            Setters = { new Setter(Border.OpacityProperty, 0.35) }
        });

        animation.Children.Add(new KeyFrame
        {
            Cue = new Cue(0.5),
            Setters = { new Setter(Border.OpacityProperty, 0.05) }
        });

        animation.Children.Add(new KeyFrame
        {
            Cue = new Cue(1),
            Setters = { new Setter(Border.OpacityProperty, 0.35) }
        });

        animation.RunAsync(glow);
    }

    private async void AnimateSOS(Border glow)
    {
        while (true)
        {
            for (int i = 0; i < 3; i++)
            {
                glow.Opacity = 0.35;
                await Task.Delay(150);
                glow.Opacity = 0.05;
                await Task.Delay(150);
            }

            for (int i = 0; i < 3; i++)
            {
                glow.Opacity = 0.35;
                await Task.Delay(400);
                glow.Opacity = 0.05;
                await Task.Delay(400);
            }

            for (int i = 0; i < 3; i++)
            {
                glow.Opacity = 0.35;
                await Task.Delay(150);
                glow.Opacity = 0.05;
                await Task.Delay(150);
            }

            await Task.Delay(800);
        }
    }

    private Image LoadImage(string uriString, int size)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(uriString) || !uriString.Contains("avares://"))
                uriString = "avares://RAID-Util/Assets/Icons/disk-hdd.png";

            if (!_iconCache.TryGetValue(uriString, out var cached))
            {
                var uri = new Uri(uriString);
                using var stream = AssetLoader.Open(uri);
                cached = new Bitmap(stream);
                _iconCache[uriString] = cached;
            }

            return new Image
            {
                Source = cached,
                Width = size,
                Height = size
            };
        }
        catch
        {
            const string fallback = "avares://RAID-Util/Assets/Icons/disk-hdd.png";

            if (!_iconCache.TryGetValue(fallback, out var cached))
            {
                var uri = new Uri(fallback);
                using var stream = AssetLoader.Open(uri);
                cached = new Bitmap(stream);
                _iconCache[fallback] = cached;
            }

            return new Image
            {
                Source = cached,
                Width = size,
                Height = size
            };
        }
    }

    private void OpenArrayConfigWindow()
    {
        if (_selectedArray == null)
            return;

        var win = new ArrayConfigWindow(_selectedArray);
        win.ShowDialog(GetWindow());
    }

    private void OnAttached(object? sender, VisualTreeAttachmentEventArgs e)
    {
        DebugConsole.WriteLine("[RAIDVIEW] Attached → Auto-refresh started");
        StartProgressAutoRefresh();
    }

    private void OnDetached(object? sender, VisualTreeAttachmentEventArgs e)
    {
        DebugConsole.WriteLine("[RAIDVIEW] Detached → Auto-refresh stopped");
        StopProgressAutoRefresh();
    }

    // ----------------- BOTONES Y ACCIONES RAID -----------------

    private async void OnAssembleArraysClicked(object? sender, RoutedEventArgs e)
    {
        var service = RaidService.Instance;
        var parent = GetWindow();

        var incomplete = _arrays
            .Where(a => a.IsIncomplete)
            .ToList();

        if (incomplete.Count > 0)
        {
            var details = string.Join("\n", incomplete.Select(a =>
                $"• {a.Name}: {a.MissingDeviceCount} of {a.ExpectedDeviceCount} disks missing " +
                $"({a.Disks.Count} present)"));

            var proceed = await ShowConfirm(
                "Incomplete arrays detected",
                "These arrays do not have all their member disks:\n\n" +
                details +
                "\n\nThey will be skipped. Connect the missing disks first. " +
                "Assemble the remaining complete arrays now?");

            if (!proceed)
                return;
        }

        var loading = new LoadingDialog("Assembling arrays...");
        loading.Show(parent);

        await Task.Delay(50);

        (bool Ok, string Message) result;

        try
        {
            result = await Task.Run(() => service.AutoAssembleDetailedAsync());
        }
        finally
        {
            loading.Close();
        }

        if (!result.Ok)
        {
            NotificadorLinux.Enviar("Error assembling arrays.", 6000, "critical");
            await ShowInfo("Error", result.Message);
            await LoadRaidAsync();
            return;
        }

        if (result.Message.Contains("Skipped", StringComparison.OrdinalIgnoreCase))
            NotificadorLinux.Enviar("Some arrays were skipped because disks are missing.", 8000, "critical");

        await ShowInfo("Assemble", result.Message);
        await LoadRaidAsync();
    }

    private async void OnInitializeClicked(object? sender, RoutedEventArgs e)
    {
        if (_selectedArray == null)
        {
            await ShowInfo("Error", "Select an array first.");
            return;
        }

        var array = _selectedArray;

        var dlg = new FormatArrayDialog(array.Name);
        var owner = this.GetVisualRoot() as Window;
        var result = await dlg.ShowDialog<FormatArrayResult?>(owner ?? new Window());

        if (result == null)
            return;

        var loading = new LoadingDialog($"Initializing {array.Name}...");
        loading.Show(owner ?? new Window());

        var ok = false;

        try
        {
            ok = await Task.Run(async () =>
            {
                var service = RaidService.Instance;

                return await service.InitializeArrayAsync(
                    array.Path,
                    result.Filesystem,
                    result.Label
                );
            });
        }
        catch (Exception ex)
        {
            NotificadorLinux.Enviar($"Initialize error:\n{ex.Message}", 6000, "critical");
            await ShowInfo("Error", $"Could not initialize the array:\n{ex.Message}");
            loading.Close();
            return;
        }
        finally
        {
            loading.Close();
        }

        if (!ok)
        {
            NotificadorLinux.Enviar($"Initialize error:\n{array.Name}", 6000, "critical");
            await ShowInfo("Error", "Could not initialize the array.");
            return;
        }

        await ShowInfo("Success", $"The array {array.Name} was initialized.");
        BtnRefreshArrays.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }

    private async Task<bool> ShowConfirm(string title, string message)
    {
        var dlg = new ConfirmDialog(title, message);
        var owner = this.GetVisualRoot() as Window;

        if (owner != null)
            return await dlg.ShowDialog<bool>(owner);

        return await dlg.ShowDialog<bool>(new Window());
    }

    private async Task<bool> ShowInfo(string title, string message)
    {
        var dlg = new InfoDialog(title, message);
        var owner = this.GetVisualRoot() as Window;

        if (owner != null)
            return await dlg.ShowDialog<bool>(owner);

        return await dlg.ShowDialog<bool>(new Window());
    }

    private void LoadFakeData()
    {
        _arrays = new List<RaidArrayInfo>
        {
            new()
            {
                Name = "md0",
                Path = "/dev/md0",
                Level = "RAID1",
                State = RaidArrayState.Clean,
                StateIcon = "avares://RAID-Util/Assets/Icons/array-ok.png",
                IsExpanded = false,
                IsMounted = true,
                PersistMount = true,
                MountPath = "/mnt/md0",
                TotalSize = "500 GB",
                UsableSize = "500 GB",
                ParitySize = "0 GB",
                AverageTemp = 34,
                DiskSummary = "2× SSD SATA",
                Uptime = "12 days",
                RebuildProgress = 0,
                RebuildETA = "",
                Disks = new List<RaidDiskInfo>
                {
                    new()
                    {
                        Name = "sda1",
                        Model = "Samsung SSD 860 EVO",
                        Size = "500G",
                        RaidMembership = RaidMembership.Active,
                        State = "OK",
                        Icon = "avares://RAID-Util/Assets/Icons/disk-ssd.png",
                        ArrayName = "md0"
                    },
                    new()
                    {
                        Name = "sdb1",
                        Model = "Samsung SSD 860 EVO",
                        Size = "500G",
                        RaidMembership = RaidMembership.Active,
                        State = "OK",
                        Icon = "avares://RAID-Util/Assets/Icons/disk-ssd.png",
                        ArrayName = "md0"
                    }
                }
            },
            new()
            {
                Name = "md1",
                Path = "/dev/md1",
                Level = "RAID5",
                State = RaidArrayState.Degraded,
                StateIcon = "avares://RAID-Util/Assets/Icons/array-caution.png",
                IsExpanded = true,
                IsMounted = false,
                PersistMount = false,
                MountPath = "/mnt/md1",
                TotalSize = "3 TB",
                UsableSize = "2 TB",
                ParitySize = "1 TB",
                AverageTemp = 41,
                DiskSummary = "3× HDD 7200 RPM",
                Uptime = "3 days",
                RebuildProgress = 37,
                RebuildETA = "12 min",
                Disks = new List<RaidDiskInfo>
                {
                    new()
                    {
                        Name = "sdc1",
                        Model = "WD Blue 1TB",
                        Size = "1T",
                        RaidMembership = RaidMembership.Active,
                        State = "OK",
                        Icon = "avares://RAID-Util/Assets/Icons/disk-hdd.png",
                        ArrayName = "md1"
                    },
                    new()
                    {
                        Name = "sdd1",
                        Model = "WD Blue 1TB",
                        Size = "1T",
                        RaidMembership = RaidMembership.Active,
                        State = "OK",
                        Icon = "avares://RAID-Util/Assets/Icons/disk-hdd.png",
                        ArrayName = "md1"
                    },
                    new()
                    {
                        Name = "sde1",
                        Model = "WD Blue 1TB",
                        Size = "1T",
                        RaidMembership = RaidMembership.Faulty,
                        State = "FAULTY",
                        Icon = "avares://RAID-Util/Assets/Icons/disk-hdd.png",
                        ArrayName = "md1"
                    }
                }
            }
        };

        _selectedArray = _arrays.FirstOrDefault();
        BuildUI();
    }

    private async void OnCreateArrayClicked(object? sender, RoutedEventArgs e)
    {
        var parent = GetWindow();
        var service = RaidService.Instance;

        var allDisks = await service.GetAllDisksAsync();

        var freeDisks = allDisks
            .Where(d =>
                (d.RaidMembership == RaidMembership.None ||
                 d.Role.Equals("removed", StringComparison.OrdinalIgnoreCase)) &&
                !d.IsMounted &&
                (d.Children == null || d.Children.Count == 0) &&
                !d.IsSystemDisk)
            .ToList();

        if (freeDisks.Count == 0)
        {
            await new InfoDialog("No disks", "No free disks available to create a RAID array.")
                .ShowDialog(parent);
            return;
        }

        var dialog = new CreateArrayDialog(freeDisks);
        var result = await dialog.ShowDialog<CreateArrayResult?>(parent);

        if (result == null)
            return;

        var loading = new LoadingDialog("Creating RAID array...");
        var loadingTask = loading.ShowDialog(parent);

        bool ok = false;

        try
        {
            if (IsFakeMode)
            {
                CreateFakeArray(result);
                ok = true;
            }
            else
            {
                ok = await Task.Run(() =>
                    service.CreateArray(result.Level, result.Disks, result.FriendlyName));
            }
        }
        catch (Exception ex)
        {
            NotificadorLinux.Enviar($"Error creating array:\n{ex.Message}", 6000, "critical");
            return;
        }
        finally
        {
            loading.Close();
            await loadingTask;
        }

        if (!ok)
        {
            NotificadorLinux.Enviar("Error creating RAID array.", 6000, "critical");

            await new InfoDialog("Error", "Failed to create RAID array.")
                .ShowDialog(parent);

            return;
        }

        await new InfoDialog("Success", "RAID array created successfully.")
            .ShowDialog(parent);

        await LoadRaidAsync(true);
    }

    private void CreateFakeArray(CreateArrayResult result)
    {
        var fakeArray = new RaidArrayInfo
        {
            Name = result.FriendlyName,
            Path = $"/dev/{result.FriendlyName}",
            Level = result.Level,
            State = RaidArrayState.Clean,
            StateIcon = "avares://RAID-Util/Assets/Icons/array-ok.png",
            Disks = result.Disks,
            DiskSummary = $"{result.Disks.Count}× Disk",
            TotalSize = $"{result.Disks.Count * 100} GB",
            UsableSize = EstimateFakeUsableSize(result.Level, result.Disks.Count),
            ParitySize = EstimateFakeParity(result.Level, result.Disks.Count),
            Uptime = "0 min"
        };

        _arrays.Add(fakeArray);
        _selectedArray = fakeArray;
        BuildUI();
    }

    private string EstimateFakeUsableSize(string level, int count)
    {
        return level switch
        {
            "RAID1" => "100 GB",
            "RAID5" => $"{(count - 1) * 100} GB",
            "RAID6" => $"{(count - 2) * 100} GB",
            "RAID10" => $"{count / 2 * 100} GB",
            _ => $"{count * 100} GB"
        };
    }

    private string EstimateFakeParity(string level, int count)
    {
        return level switch
        {
            "RAID5" => "100 GB",
            "RAID6" => "200 GB",
            "RAID10" => $"{count / 2 * 100} GB (mirrored)",
            _ => "0 GB"
        };
    }

    private async void OnDeleteArrayClicked(object? sender, RoutedEventArgs e)
    {
        if (_selectedArray == null)
        {
            await ShowInfo("No array selected", "Please select an array before deleting.");
            return;
        }

        var array = _selectedArray;

        var dialog = new ConfirmDialog(
            $"Delete array {array.Name}?",
            "This action cannot be undone."
        );

        var result = await dialog.ShowDialog<bool>(GetWindow());
        if (!result)
            return;

        if (IsFakeMode)
        {
            _arrays.Remove(array);
            _selectedArray = _arrays.FirstOrDefault();
            SyncSelectionButtons();
            BuildUI();
            return;
        }

        bool ok;

        using (LoadingService.Show("Deleting array..."))
        {
            var service = RaidService.Instance;

            ok = await Task.Run(() =>
                service.DeleteArrayAsync(array)
            );
        }

        if (!ok)
        {
            NotificadorLinux.Enviar($"Deletion incomplete:\n{array.Name}", 6000, "critical");
            await ShowInfo(
                "Deletion incomplete",
                "The array could not be fully deleted. Some operations failed.\n\n" +
                "Please check the logs for more details."
            );
            return;
        }

        await ShowInfo(
            "Array deleted",
            $"The array {array.Name} has been successfully deleted."
        );

        _arrays.Remove(array);
        _selectedArray = null;
        SyncSelectionButtons();

        await LoadRaidAsync();
    }

    private Window GetWindow()
    {
        return (Window)VisualRoot!;
    }

    private async void OnRefreshArraysClicked(object? sender, RoutedEventArgs e)
    {
        _selectedArray = null;
        SyncSelectionButtons();

        await LoadRaidAsync();
    }

    private void OnConfigArraysClicked(object? sender, RoutedEventArgs e)
    {
        OpenArrayConfigWindow();
    }

    public Task RefreshArraysAsync()
    {
        return LoadRaidAsync();
    }

    private async Task LoadRaidAsync(bool afterCreate = false)
    {
        try
        {
            if (IsFakeMode)
            {
                LoadFakeData();

                if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktopFake)
                    (desktopFake.MainWindow as MainWindow)?.UpdateStatus("Fake RAID data loaded.");

                return;
            }

            using (LoadingService.Show("Loading RAID arrays..."))
            {
                var (arrays, disks) = await Task.Run(async () =>
                {
                    var service = RaidService.Instance;

                    if (afterCreate)
                        await Task.Delay(150);

                    var arraysTask = service.GetArraysAsync(includeStopped: true);
                    var disksTask = service.GetAllDisksAsync();

                    await Task.WhenAll(arraysTask, disksTask);

                    return (await arraysTask ?? new List<RaidArrayInfo>(),
                        await disksTask ?? new List<RaidDiskInfo>());
                });

                var persisted = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
                foreach (var arr in arrays)
                    persisted[arr.Name] = await RaidService.Instance.IsPersistedAsync(arr);

                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    foreach (var arr in arrays)
                        arr.PersistMount = persisted.TryGetValue(arr.Name, out var p) && p;

                    SetArrays(arrays);

                    if (afterCreate && arrays.Count > 0)
                    {
                        var last = arrays.Last();
                        last.IsExpanded = true;
                        _selectedArray = last;
                        SyncSelectionButtons();
                    }

                    BuildUI();

                    if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
                        (desktop.MainWindow as MainWindow)?.UpdateStatus("RAID information refreshed.");
                });
            }

            await WarnAboutIncompleteArraysAsync();
        }
        catch (Exception ex)
        {
            LogService.Error("[RAIDVIEW] LoadRaidAsync() EXCEPTION:");
            LogService.Error(ex.ToString());

            NotificadorLinux.Enviar($"Error loading RAID information:\n{ex.Message}", 6000, "critical");
            await ShowInfo("Error", $"Error loading RAID information:\n{ex.Message}");

            if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
                (desktop.MainWindow as MainWindow)?.UpdateStatus("Error loading RAID information.");
        }
    }

    private async Task WarnAboutIncompleteArraysAsync()
    {
        var currentNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var changed = new List<RaidArrayInfo>();

        foreach (var array in _arrays.Where(a => a.IsStopped))
        {
            currentNames.Add(array.Name);

            var members = string.Join(",",
                array.Disks
                    .Select(d => d.Name)
                    .OrderBy(n => n, StringComparer.OrdinalIgnoreCase));

            var signature =
                $"{array.Level}|{array.ExpectedDeviceCount}|{array.MissingDeviceCount}|{members}";

            var isNewOrChanged =
                !_knownStoppedArrayStates.TryGetValue(array.Name, out var previous) ||
                !string.Equals(previous, signature, StringComparison.Ordinal);

            _knownStoppedArrayStates[array.Name] = signature;

            if (isNewOrChanged && array.IsIncomplete)
                changed.Add(array);
        }

        // Olvidar arrays que ya no están detenidos (se ensamblaron o borraron).
        foreach (var stale in _knownStoppedArrayStates.Keys
                     .Where(name => !currentNames.Contains(name))
                     .ToList())
        {
            _knownStoppedArrayStates.Remove(stale);
        }

        if (changed.Count == 0)
            return;

        foreach (var array in changed)
        {
            NotificadorLinux.Enviar(
                $"Array {array.Name} is incomplete: " +
                $"{array.MissingDeviceCount} of {array.ExpectedDeviceCount} disks missing.",
                8000,
                "critical");
        }

        var details = string.Join("\n", changed.Select(array =>
            $"• {array.Name}: {array.MissingDeviceCount} of {array.ExpectedDeviceCount} disks missing " +
            $"({array.Disks.Count} present)"));

        await ShowInfo(
            "RAID array changed",
            "One or more stopped arrays do not have all their member disks:\n\n" +
            details +
            "\n\nConnect the missing disks before using Assemble. Starting an array with " +
            "missing disks can leave it degraded or fail.");
    }

    private string GetStateIcon(RaidArrayState state)
    {
        return state switch
        {
            RaidArrayState.Clean or RaidArrayState.Active =>
                "avares://RAID-Util/Assets/Icons/array-ok.png",

            RaidArrayState.Degraded or RaidArrayState.Rebuilding or RaidArrayState.Resync =>
                "avares://RAID-Util/Assets/Icons/array-caution.png",

            RaidArrayState.ReadOnly =>
                "avares://RAID-Util/Assets/Icons/array-readonly.png",

            RaidArrayState.Failed =>
                "avares://RAID-Util/Assets/Icons/array-error.png",

            RaidArrayState.Inactive =>
                "avares://RAID-Util/Assets/Icons/array-readonly.png",

            _ =>
                "avares://RAID-Util/Assets/Icons/array-caution.png"
        };
    }

    private async Task OnMoreMenuClick(RaidArrayInfo array, string? action)
    {
        var service = RaidService.Instance;

        if (array == null)
        {
            await ShowConfirm("Error", "Array not found.");
            return;
        }

        var act = action?.Trim().ToLowerInvariant() ?? "";

        if (array.IsStopped)
        {
            if (act == "details")
            {
                var lines = new List<string>
                {
                    $"Array     : {array.Name}",
                    $"Path      : {array.Path}",
                    $"Level     : {array.Level}",
                    "State     : stopped (not assembled)",
                    $"Expected  : {array.ExpectedDeviceCount} disks",
                    $"Detected  : {array.Disks.Count} disks",
                    $"Missing   : {array.MissingDeviceCount}",
                    $"Size      : {array.TotalSize}",
                    ""
                };

                foreach (var disk in array.Disks)
                    lines.Add($"  {disk.Name} : {disk.Size} : {disk.Role}");

                var ownerDlg = this.GetVisualRoot() as Window;
                var dlg = new ConsoleDialog($"Array Details — {array.Name}", string.Join("\n", lines));

                if (ownerDlg != null)
                    await dlg.ShowDialog(ownerDlg);
                else
                    await dlg.ShowDialog(new Window());

                return;
            }

            if (act == "assemble")
            {
                await AssembleArrayUI(array);
                return;
            }

            await ShowInfo(
                "Array stopped",
                $"{array.Name} is not assembled. Use the Assemble button to start it. " +
                (array.IsIncomplete
                    ? $"Warning: {array.MissingDeviceCount} of {array.ExpectedDeviceCount} disks are missing."
                    : "All member disks are present."));
            return;
        }

        bool isRaid0 = array.IsRaid0;
        bool isLinear = array.IsLinear;

        if ((isRaid0 || isLinear) && act is not ("stop" or "details" or "toggle_persist"))
        {
            await ShowConfirm("Error", "This RAID level does not support this action.");
            return;
        }

        if (array.State == RaidArrayState.Failed && act != "details")
        {
            await ShowConfirm("Error", "This array is in FAILED state. Only details are available.");
            return;
        }

        bool isMountedRO = false;

        if (array.IsMounted && !string.IsNullOrWhiteSpace(array.MountPath))
            isMountedRO = MountService.IsMountedReadOnly(array.MountPath);

        try
        {
            switch (act)
            {
                case "toggle_persist":
                {
                    var parent = this.GetVisualRoot() as Window;

                    if (!array.PersistMount)
                    {
                        using (LoadingService.Show("Persisting mount...", parent))
                        {
                            var ok = await service.PersistMountAsync(array);

                            if (!ok)
                            {
                                NotificadorLinux.Enviar("Error persisting mount.", 6000, "critical");
                            }
                            else
                            {
                                array.PersistMount = true;
                                SyncPersistConfig(array);
                                NotificadorLinux.Enviar("Mount persisted.", 6000, "info");
                                await RefreshArraysAsync();
                            }
                        }
                    }
                    else
                    {
                        using (LoadingService.Show("Removing persistent mount...", parent))
                        {
                            var ok = await service.RemovePersistMountAsync(array);

                            if (!ok)
                            {
                                NotificadorLinux.Enviar("Error removing persistent mount.", 6000, "critical");
                            }
                            else
                            {
                                array.PersistMount = false;
                                SyncPersistConfig(array);
                                NotificadorLinux.Enviar("Persistent mount removed.", 6000, "info");
                                await RefreshArraysAsync();
                            }
                        }
                    }

                    break;
                }

                case "resync":
                    if (!array.SupportsRepair)
                    {
                        await ShowConfirm("Error", "This RAID level does not support resync.");
                        return;
                    }

                    if (array.IsOperationActive)
                    {
                        await ShowConfirm("Info", "This array is already running an operation.");
                        return;
                    }

                    if (isMountedRO)
                    {
                        await ShowConfirm("Error", "Array is mounted read-only. Cannot start resync.");
                        return;
                    }

                    if (!await service.StartArrayResyncAsync(array.Name))
                    {
                        await ShowInfo(
                            "Resync",
                            "The array did not start a resync. It may already be " +
                            "consistent or busy. Check the log for details.");
                        await LoadRaidAsync();
                        return;
                    }

                    array.State = RaidArrayState.Resync;
                    array.RebuildProgress = 0;
                    array.RebuildETA = "N/A";
                    UpdateArrayCardProgress(array);

                    var ownerrs = this.GetVisualRoot() as Window;
                    var dlgrb = new RebuildDialog(array.Name);

                    if (ownerrs != null)
                        await dlgrb.ShowDialog(ownerrs);
                    else
                        await dlgrb.ShowDialog(new Window());

                    break;

                case "check":
                    if (!array.SupportsCheck)
                    {
                        await ShowConfirm("Error", "This RAID level does not support consistency checks.");
                        return;
                    }

                    if (!array.IsMounted)
                    {
                        await ShowConfirm("Error", "Array must be mounted to perform a check.");
                        return;
                    }

                    if (array.IsOperationActive)
                    {
                        await ShowConfirm("Error", "Cannot check while another operation is in progress.");
                        return;
                    }

                    array.State = RaidArrayState.Resync;
                    array.RebuildProgress = 0;
                    array.RebuildETA = "N/A";
                    UpdateArrayCardProgress(array);

                    await service.ForceArrayCheckAsync(array.Name);
                    await ShowConfirm("Success", "Check started.");
                    break;

                case "repair":
                    if (!array.SupportsRepair)
                    {
                        await ShowConfirm("Error", "This RAID level does not support repair.");
                        return;
                    }

                    if (!array.IsDegraded)
                    {
                        await ShowConfirm("Error", "Repair is only available for degraded arrays.");
                        return;
                    }

                    if (!array.Disks.Any(d => d.RaidMembership == RaidMembership.Spare))
                    {
                        await ShowConfirm("Error", "No spare disk available for repair.");
                        return;
                    }

                    if (array.IsOperationActive)
                    {
                        await ShowConfirm("Error", "Cannot repair while another operation is in progress.");
                        return;
                    }

                    array.State = RaidArrayState.Rebuilding;
                    array.RebuildProgress = 0;
                    array.RebuildETA = "N/A";
                    UpdateArrayCardProgress(array);

                    await service.ForceArrayRepairAsync(array.Name);
                    await ShowConfirm("Success", "Repair started.");
                    break;

                case "stop":
                {
                    bool ok;
                    string msg;

                    // Si el timestamp de sudo caducó, pide la contraseña antes de
                    // abrir el diálogo de carga: LoadingDialog es Topmost y taparía
                    // al PasswordDialog.
                    try
                    {
                        await Task.Run(() => PrivilegeSession.RunRootAsync(new[] { "true" }));
                    }
                    catch (Exception ex)
                    {
                        await ShowConfirm("Authentication failed", ex.Message);
                        return;
                    }

                    using (LoadingService.Show("Stopping array...", this.GetVisualRoot() as Window))
                    {
                        (ok, msg) = await Task.Run(() => service.StopArraySafeAsync(array.Name));
                    }

                    if (!ok)
                    {
                        NotificadorLinux.Enviar($"Error stopping array:\n{msg}", 6000, "critical");
                        await ShowConfirm("Error", msg);
                        return;
                    }

                    await ShowConfirm("Success", msg);
                    await LoadRaidAsync();
                    break;
                }

                case "add_disk":
                    await AddDiskToArrayUI(array);
                    break;

                case "details":
                {
                    var detail = await service.GetArrayDetailsAsync(array.Name);

                    var dlg = new ConsoleDialog($"Array Details — {array.Name}", detail);
                    var owner1 = this.GetVisualRoot() as Window;

                    if (owner1 != null)
                        await dlg.ShowDialog(owner1);
                    else
                        await dlg.ShowDialog(new Window());

                    break;
                }

                case "reshape":
                    if (!ArrayOperationsService.CanExpand(array))
                    {
                        await ShowConfirm("Not allowed", "This array cannot be expanded.");
                        return;
                    }

                    int active = array.Disks.Count(d => d.RaidMembership == RaidMembership.Active);
                    int spares = array.Disks.Count(d => d.RaidMembership == RaidMembership.Spare);
                    int newCount = active + spares;

                    if (newCount <= active)
                    {
                        await ShowConfirm("Not allowed", "No spare disks are available to expand this array.");
                        return;
                    }

                    bool confirm = await ShowConfirm(
                        "Expand RAID Array",
                        $"Expand array {array.Name} from {active} to {newCount} devices?\n" +
                        "This will start a RAID reshape."
                    );

                    if (!confirm)
                        return;

                    array.State = RaidArrayState.Reshaping;
                    array.Operation = "reshape";
                    array.RebuildProgress = 0;
                    array.RebuildETA = "Starting...";
                    array.RebuildSpeed = "N/A";
                    UpdateArrayCardProgress(array);

                    var owner = this.GetVisualRoot() as Window;
                    OperationResult op;

                    using (LoadingService.Show("Starting RAID reshape...", owner))
                    {
                        op = await ArrayOperationsService.StartGrowAsync(array, newCount);
                    }

                    if (!op.Success)
                    {
                        await ShowInfo("Reshape failed", op.Message);
                        await LoadRaidAsync();
                        break;
                    }

                    NotificadorLinux.Enviar($"Reshape started on {array.Name}", 6000, "info");
                    await LoadRaidAsync();

                    _ = Task.Run(async () =>
                    {
                        var completed = await ArrayOperationsService.CompleteGrowAsync(array);
                        await Dispatcher.UIThread.InvokeAsync(async () =>
                        {
                            NotificadorLinux.Enviar(completed.Message, 8000, "info");
                            await RefreshArraysQuietAsync();
                        });
                    });
                    break;

                default:
                    await ShowConfirm("Error", $"Unknown action '{action}'.");
                    break;
            }
        }
        catch (Exception ex)
        {
            NotificadorLinux.Enviar($"Array action error:\n{ex.Message}", 6000, "critical");
            await ShowInfo("Error", $"Array action failed:\n{ex.Message}");
        }
    }

    private static void SyncPersistConfig(RaidArrayInfo array)
    {
        // El estado real de persistencia vive en /etc/fstab. Se refleja en el
        // JSON para que la ventana Config no muestre un valor desfasado.
        try
        {
            var cfg = ArrayConfigService.Load(array.BaseName);
            if (cfg.PersistMount == array.PersistMount)
                return;

            cfg.PersistMount = array.PersistMount;
            ArrayConfigService.Save(array.BaseName, cfg);
        }
        catch (Exception ex)
        {
            LogService.Debug($"[PERSIST] Could not sync config for {array.Name}: {ex.Message}");
        }
    }

    private async Task AssembleArrayUI(RaidArrayInfo array)
    {
        if (array.IsIncomplete)
        {
            await ShowInfo(
                "Incomplete array",
                $"{array.Name} is missing {array.MissingDeviceCount} of " +
                $"{array.ExpectedDeviceCount} disks. Connect the missing disks before " +
                "assembling it.");
            return;
        }

        var parent = GetWindow();
        var loading = new LoadingDialog($"Assembling {array.Name}...");
        loading.Show(parent);

        (bool Ok, string Message) result;

        try
        {
            result = await Task.Run(() => RaidService.Instance.AssembleArrayAsync(array));
        }
        finally
        {
            loading.Close();
        }

        if (!result.Ok)
            NotificadorLinux.Enviar($"Error assembling {array.Name}.", 6000, "critical");

        await ShowInfo("Assemble", result.Message);
        await LoadRaidAsync();
    }

    private async Task RemoveDiskFromArrayUI(RaidArrayInfo array, string diskName)
    {
        try
        {
            var owner = this.GetVisualRoot() as Window;

            string normalized = RaidService.NormalizeDev(diskName);

            var disk = array.Disks.FirstOrDefault(d =>
                d.Name.Equals(diskName, StringComparison.OrdinalIgnoreCase) ||
                RaidService.NormalizeDev(d.Name).Equals(normalized, StringComparison.OrdinalIgnoreCase)
            );

            if (disk != null)
                normalized = RaidService.NormalizeDev(disk.Name);

            var confirm = new ConfirmDialog(
                "Remove Disk",
                $"Are you sure you want to remove {normalized} from {array.Name}?"
            );

            var ok = await confirm.ShowDialog<bool>(owner ?? new Window());
            if (!ok)
                return;

            var loading = new LoadingDialog($"Removing {normalized}...");
            loading.Show(owner ?? new Window());

            try
            {
                var service = RaidService.Instance;

                bool removed = await service.RemoveDiskFromArrayAsync(array.Name, normalized);

                if (!removed)
                {
                    NotificadorLinux.Enviar(
                        $"Error removing disk:\n{normalized} from {array.Name}", 6000, "critical");

                    await ShowConfirm(
                        "Error removing disk",
                        $"mdadm could not remove {normalized} from {array.Name}.\n" +
                        "Check logs for details."
                    );
                    return;
                }

                await LoadRaidAsync();
            }
            finally
            {
                loading.Close();
            }

            NotificadorLinux.Enviar(
                $"Disk removed and cleaned:\n{normalized} removed from {array.Name}"
            );
        }
        catch (Exception ex)
        {
            NotificadorLinux.Enviar($"Exception removing disk:\n{ex.Message}", 6000, "critical");
            await ShowInfo("Error", $"Exception removing disk:\n{ex.Message}");
        }
    }

    private async Task AddDiskToArrayUI(RaidArrayInfo array)
    {
        var service = RaidService.Instance;

        var allDisks = await service.GetAllDisksAsync();

        var candidates = allDisks
            .Where(d =>
                (d.RaidMembership == RaidMembership.None ||
                 d.Role.Equals("removed", StringComparison.OrdinalIgnoreCase)) &&
                !d.IsMounted &&
                (d.Children == null || d.Children.Count == 0) &&
                !d.IsSystemDisk)
            .ToList();

        if (array.IsOperationActive)
        {
            await ShowConfirm(
                "Array is busy",
                "You cannot add disks while the array is reshaping or rebuilding.\n\n" +
                "Wait until the operation completes.");
            return;
        }

        if (candidates.Count == 0)
        {
            await ShowConfirm(
                "No disks available",
                "There are no valid free disks to add.");
            return;
        }

        var dlg = new SelectDiskDialog(candidates);
        var owner = this.GetVisualRoot() as Window;

        var selectedDisk = await dlg.ShowDialog<string?>(owner ?? new Window());
        if (string.IsNullOrWhiteSpace(selectedDisk))
            return;

        using (LoadingService.Show("Adding disk to array..."))
        {
            var ok = await service.AddDiskToArrayAsync(array.Name, selectedDisk);

            if (!ok)
            {
                NotificadorLinux.Enviar(
                    $"Error adding disk:\n{selectedDisk} → {array.Name}", 6000, "critical");

                await ShowConfirm("Error", "Failed to add disk to array.");
                return;
            }
        }

        await LoadRaidAsync();
    }
}