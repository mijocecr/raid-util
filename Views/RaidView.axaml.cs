using System;
using System.Collections.Generic;
using System.IO;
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
    private static readonly Thickness DiskCardPadding = new(12);
    private static readonly Thickness DiskCardMargin = new(0, 0, 0, 10);
    private static readonly CornerRadius DiskCardRadius = new(8);

    private static readonly Thickness CardPadding = new(12);
    private static readonly Thickness CardMargin = new(0, 0, 0, 8);
    private static readonly CornerRadius CardRadius = new(10);
    private static readonly CornerRadius GlowRadius = new(14);

    private static readonly Thickness ExpandedPadding = new(16);
    private static readonly Thickness ExpandedMargin = new(0, 0, 0, 16);
    private static readonly CornerRadius ExpandedRadius = new(10);

    private static readonly ContextMenu ArrayMenu = new()
    {
        Items =
        {
            new MenuItem { Header = "Start resync/rebuild", Tag = "resync" },
            new MenuItem { Header = "Force check", Tag = "check" },
            new MenuItem { Header = "Force repair", Tag = "repair" },
            new MenuItem { Header = "Stop array", Tag = "stop" },
            new MenuItem { Header = "Details", Tag = "details" },
            new MenuItem { Header = "Add disk to array", Tag = "add_disk" },
            new MenuItem { Header = "Reshape Array (Expand)", Tag = "reshape" },
            new MenuItem { Header = "Mount persistence", Tag = "toggle_persist" }

        }
    };

    private readonly Dictionary<string, Border> _progressBars = new();
    private readonly Dictionary<string, TextBlock> _progressLabels = new();
    private CancellationTokenSource? _progressCts;

    private static readonly Dictionary<string, IImage> _iconCache = new();

    private List<RaidArrayInfo> _arrays = new();
    private RaidArrayInfo? _selectedArray;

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

        BtnDeleteArray.IsEnabled = false;
        BtnConfigArrays.IsEnabled = false;
        BtnInitialize.IsEnabled = false;

        foreach (var item in ArrayMenu.Items.OfType<MenuItem>())
        {
            item.Click += (_, _) =>
            {
                if (_selectedArray != null)
                    OnMoreMenuClick(_selectedArray, item.Tag?.ToString());
            };
        }

    }

    public bool IsFakeMode => false;

    // ----------------- ESTADO DE ARRAYS -----------------

    public void SetArrays(List<RaidArrayInfo> arrays)
    {
        var expanded = _arrays
            .Where(a => a.IsExpanded)
            .Select(a => a.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var selected = _arrays
            .Where(a => a.IsSelected)
            .Select(a => a.Name)
            .FirstOrDefault();

        var monitoring = _monitoringArrayName;

        _arrays = arrays ?? new List<RaidArrayInfo>();

        foreach (var a in _arrays)
        {
            a.IsExpanded = expanded.Contains(a.Name);
            a.IsSelected = selected != null &&
                           a.Name.Equals(selected, StringComparison.OrdinalIgnoreCase);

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

            a.DiskSummary = $"{a.Disks.Count}× Disk";

            if (a.RebuildProgress < 0 || a.RebuildProgress > 100)
                a.RebuildProgress = 0;

            if (string.IsNullOrWhiteSpace(a.RebuildETA))
                a.RebuildETA = "N/A";
        }
    }

    // ----------------- UI PRINCIPAL -----------------

    private void BuildUI()
    {
        if (_isBuildingUI)
            return;

        _isBuildingUI = true;

        if (ListArrays == null)
        {
            _isBuildingUI = false;
            Dispatcher.UIThread.Post(BuildUI);
            return;
        }

        if (_arrays == null || _arrays.Count == 0)
        {
            ListArrays.Children.Clear();
            _isBuildingUI = false;
            return;
        }

        ListArrays.Children.Clear();
        _progressBars.Clear();
        _progressLabels.Clear();

        foreach (var array in _arrays)
        {
            array.Disks = array.Disks?
                .Where(d => !string.IsNullOrWhiteSpace(d.ArrayName))
                .ToList() ?? new List<RaidDiskInfo>();

            var card = BuildArrayCard(array);
            ListArrays.Children.Add(card);

            if (array.IsExpanded)
            {
                var expanded = BuildExpandedCard(array);
                expanded.Tag = $"expanded:{array.Name}";
                ListArrays.Children.Add(expanded);
            }
        }

        _isBuildingUI = false;
    }

    private Color GetArrayGlowColor(RaidArrayState state)
    {
        var isDark = Application.Current!.ActualThemeVariant == ThemeVariant.Dark;

        return state switch
        {
            RaidArrayState.Clean or RaidArrayState.Active =>
                isDark ? Color.Parse("#1C69D4") : Color.Parse("#0A4FB3"),

            RaidArrayState.Degraded or RaidArrayState.Rebuilding or RaidArrayState.Resync =>
                isDark ? Color.Parse("#F2C94C") : Color.Parse("#D9B03F"),

            RaidArrayState.ReadOnly =>
                isDark ? Color.Parse("#A7C7FF") : Color.Parse("#7AA8FF"),

            RaidArrayState.Failed =>
                isDark ? Color.Parse("#D32F2F") : Color.Parse("#B71C1C"),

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

    /// <summary>
    /// Color del progreso según la operación. El reshape usa azul para
    /// distinguirlo de un resync/rebuild normal, y recovery usa ámbar porque
    /// suele implicar un disco que falló.
    /// </summary>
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

    /// <summary>
    /// Texto único del progreso, compartido por la construcción y la
    /// actualización de la tarjeta para que nunca diverjan.
    /// </summary>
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
    var safeTotalSize = array.TotalSize ?? "Unknown";
    var safePath = array.Path ?? "/dev/unknown";
    var safeParity = array.ParitySize ?? "N/A";
    var safeDisks = array.Disks ?? new List<RaidDiskInfo>();

    var activeCount = safeDisks.Count(d => d.RaidMembership == RaidMembership.Active);
    var faultyCount = safeDisks.Count(d => d.RaidMembership == RaidMembership.Faulty);

    var safeIcon = string.IsNullOrWhiteSpace(array.StateIcon)
        ? GetStateIcon(array.State)
        : array.StateIcon;

    var icon = LoadImage(safeIcon, 150);
    icon.Margin = new Thickness(4);
    icon.VerticalAlignment = VerticalAlignment.Center;

    var name = new TextBlock
    {
        Text = $"{safeName} ({safeLevel})",
        FontSize = 22,
        Foreground = (IBrush)Application.Current!.FindResource("BMWTextBrush")!,
        FontWeight = FontWeight.Bold,
        Margin = new Thickness(0, 0, 0, 4)
    };

    var info = new StackPanel { Spacing = 2 };
    info.Children.Add(name);

    var dimBrush = (IBrush)Application.Current!.FindResource("BMWTextDimBrush")!;

    info.Children.Add(new TextBlock { Text = $"State: {safeState}", FontSize = 14, Foreground = dimBrush });
    info.Children.Add(new TextBlock { Text = $"Disks: {safeDisks.Count} ({activeCount} OK, {faultyCount} Faulty)", FontSize = 14, Foreground = dimBrush });
    info.Children.Add(new TextBlock { Text = $"Size: {safeTotalSize}", FontSize = 14, Foreground = dimBrush });
    info.Children.Add(new TextBlock { Text = $"Path: {safePath}", FontSize = 14, Foreground = dimBrush });
    info.Children.Add(new TextBlock { Text = $"Persist Mount: {(array.PersistMount ? "YES" : "NO")}  Parity: {safeParity}", FontSize = 14, Foreground = dimBrush });

    // ============================================================
    //  PROGRESS BAR (resync, recovery, reshape, check, repair...)
    // ============================================================
    var opLabel = GetOperationLabel(array);
    var hasOperation = array.IsOperationActive ||
                       (array.RebuildProgress > 0 && array.RebuildProgress < 100);

    if (hasOperation)
    {
        var opColor = GetOperationColor(array);

        var opText = new TextBlock
        {
            Text = BuildProgressText(array),
            FontSize = 14,
            FontWeight = FontWeight.SemiBold,
            Foreground = new SolidColorBrush(opColor),
            Margin = new Thickness(0, 8, 0, 0)
        };

        var barContainer = new Border
        {
            Background = new SolidColorBrush(opColor, 0.18),
            Height = 12,
            CornerRadius = new CornerRadius(6),
            Margin = new Thickness(0, 2, 0, 0),
            ClipToBounds = true
        };

        var barFill = new Border
        {
            Background = new SolidColorBrush(opColor),
            HorizontalAlignment = HorizontalAlignment.Left,
            Height = 12,
            CornerRadius = new CornerRadius(6),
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

        info.Children.Add(opText);
        info.Children.Add(barContainer);

        _progressBars[safeName] = barFill;
        _progressLabels[safeName] = opText;
    }
    else if (!string.IsNullOrWhiteSpace(opLabel))
    {
        info.Children.Add(new TextBlock
        {
            Text = opLabel,
            FontSize = 14,
            Foreground = dimBrush,
            Margin = new Thickness(0, 8, 0, 0)
        });
    }

    // ============================================================
    //  CONTROLES SUPERIORES (CheckBox + More)
    // ============================================================

    var chkSelect = new CheckBox
    {
        VerticalAlignment = VerticalAlignment.Top,
        HorizontalAlignment = HorizontalAlignment.Right,
        IsChecked = _selectedArray == array
    };

    chkSelect.IsCheckedChanged += (_, _) =>
    {
        if (chkSelect.IsChecked == true)
        {
            _selectedArray = array;
            ClearOtherSelections(array);
            BtnDeleteArray.IsEnabled = true;
            BtnConfigArrays.IsEnabled = true;
            BtnInitialize.IsEnabled = true;
        }
        else
        {
            if (_selectedArray == array)
                _selectedArray = null;

            BtnDeleteArray.IsEnabled = false;
            BtnConfigArrays.IsEnabled = false;
            BtnInitialize.IsEnabled = false;
        }
    };

    var btnMore = new Button
    {
        Content = "More",
        Classes = { "MoreButton" },
        VerticalContentAlignment = VerticalAlignment.Center,
        HorizontalContentAlignment = HorizontalAlignment.Center
    };

    btnMore.Click += (_, _) =>
    {
        _selectedArray = array;

        //Actualizar texto dinámico
        foreach (var item in ArrayMenu.Items.OfType<MenuItem>())
        {
            if (item.Tag?.ToString() == "toggle_persist")
            {
                item.Header = array.PersistMount
                    ? "Remove persistent mount"
                    : "Persist mount";
            }
        }

        ArrayMenu.PlacementTarget = btnMore;
        ArrayMenu.Open(btnMore);
    };


    // ============================================================
    //  BOTÓN ADOPT RAID ARRAY (solo md127 sin persistencia)
    // ============================================================
    if (safeName == "md127" && array.PersistMount == false)
    {
        // Deshabilitar CheckBox y More
        chkSelect.IsEnabled = false;
        btnMore.IsEnabled = false;

        var adoptButton = new Button
        {
            Content = "Adopt Raid Array",
            Margin = new Thickness(0, 10, 0, 0),
            Classes = { "ActionButton" }
        };

        adoptButton.Click += (_, _) =>
        {
            OnAdoptRequested(array);
        };

        info.Children.Add(adoptButton);
    }

  
    var topRightPanel = new StackPanel
    {
        Orientation = Orientation.Horizontal,
        HorizontalAlignment = HorizontalAlignment.Right,
        VerticalAlignment = VerticalAlignment.Top,
        Spacing = 6
    };

    topRightPanel.Children.Add(chkSelect);
    topRightPanel.Children.Add(btnMore);

    var grid = new Grid
    {
        ColumnDefinitions =
        {
            new ColumnDefinition(GridLength.Auto),
            new ColumnDefinition(GridLength.Star)
        }
    };

    grid.Children.Add(icon);
    Grid.SetColumn(icon, 0);

    grid.Children.Add(info);
    Grid.SetColumn(info, 1);

    var overlay = new Grid
    {
        RowDefinitions =
        {
            new RowDefinition(GridLength.Auto),
            new RowDefinition(GridLength.Star)
        }
    };

    overlay.Children.Add(topRightPanel);
    Grid.SetRow(topRightPanel, 0);

    overlay.Children.Add(grid);
    Grid.SetRow(grid, 1);

    var glowColor = GetArrayGlowColor(array.State);
    var glowBrush = new SolidColorBrush(glowColor) { Opacity = 0.35 };

    var glowBorder = new Border
    {
        Background = glowBrush,
        CornerRadius = GlowRadius,
        Padding = new Thickness(0),
        Margin = CardMargin
    };

    var cardBorder = new Border
    {
        Background = (IBrush)Application.Current!.FindResource("BMWSurfaceElevatedBrush")!,
        CornerRadius = CardRadius,
        Cursor = new Cursor(StandardCursorType.Hand),
        Padding = CardPadding,
        Child = overlay
    };

    glowBorder.Child = cardBorder;

    AnimateArrayGlow(glowBorder);

    cardBorder.PointerPressed += (_, _) =>
    {
        array.IsExpanded = !array.IsExpanded;

        var parent = ListArrays;
        var index = parent.Children.IndexOf(glowBorder);

        if (array.IsExpanded)
        {
            NotificadorLinux.Enviar($"Monitorizing: {safeName}\n Started");
            StartMonitoringArray(array, cardBorder);

            var expanded = BuildExpandedCard(array);
            expanded.Tag = $"expanded:{safeName}";
            parent.Children.Insert(index + 1, expanded);
        }
        else
        {
            StopMonitoringArray();
            NotificadorLinux.Enviar($"Monitorizing: {safeName}\n Stopped");

            foreach (var child in parent.Children.ToList())
            {
                if (child is Border b &&
                    b.Tag is string tag &&
                    tag == $"expanded:{safeName}")
                {
                    parent.Children.Remove(b);
                    break;
                }
            }
        }
    };

    return glowBorder;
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

        // Suscribirnos al evento global del estado RAID
        RaidStateService.Instance.StateChanged += OnRaidStateChanged;

        // Sondeo propio: RaidStateService.RefreshAsync no se invoca en ningún
        // otro sitio, así que sin este bucle las barras de reshape/resync
        // nunca avanzaban. Solo se consulta mdadm cuando /proc/mdstat indica
        // que hay una operación activa, más una lectura final para confirmar
        // que terminó.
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
                    // Cancelación o CTS ya liberado al cerrar la vista.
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
        // Si la vista no está adjunta al árbol visual → no actualizar
        if (VisualRoot == null)
            return;

        var stateService = RaidStateService.Instance;
        var finished = false;

        // RaidStateService notifica desde un hilo de fondo: todos los cambios
        // de estado y de UI se hacen en el hilo de interfaz.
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

        // Al terminar la operación hay que releer el array: el estado, el
        // tamaño y los discos pueden haber cambiado (p. ej. fin de reshape).
        if (finished)
            await RefreshArraysQuietAsync();
    }

    /// <summary>
    /// Recarga los arrays sin mostrar el diálogo de carga. Se usa cuando una
    /// operación termina en segundo plano para no interrumpir al usuario.
    /// </summary>
    private async Task RefreshArraysQuietAsync()
    {
        try
        {
            var arrays = await Task.Run(() => RaidService.Instance.GetArraysAsync());
            if (arrays is null)
                return;

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                // Evitar vaciar la vista si la lectura falló de forma transitoria.
                if (arrays.Count == 0 && _arrays.Count > 0)
                    return;

                foreach (var arr in arrays)
                    arr.PersistMount = RaidService.Instance.IsPersisted(arr);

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
        if (array is null || ListArrays is null)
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

        // La operación empezó después de dibujar la tarjeta: hay que crearla
        // de nuevo para que existan la barra y el texto de progreso.
        if (!_progressLabels.TryGetValue(key, out var progressText) ||
            !_progressBars.TryGetValue(key, out var barFill))
        {
            BuildUI();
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
            Setters = { new Setter(Border.OpacityProperty, 0.85) }
        });

        animation.Children.Add(new KeyFrame
        {
            Cue = new Cue(0.5),
            Setters = { new Setter(Border.OpacityProperty, 0.65) }
        });

        animation.Children.Add(new KeyFrame
        {
            Cue = new Cue(1),
            Setters = { new Setter(Border.OpacityProperty, 0.85) }
        });

        animation.RunAsync(glowBorder);
    }

    private void ClearOtherSelections(RaidArrayInfo selected)
    {
        foreach (var arr in _arrays)
            if (arr != selected)
                arr.IsSelected = false;

        BtnDeleteArray.IsEnabled = _selectedArray != null;
    }

    private Border BuildExpandedCard(RaidArrayInfo array)
    {
        var panel = new StackPanel { Spacing = 14 };

        var textBrush = (IBrush)Application.Current!.FindResource("BMWTextBrush")!;
        var accentBrush = (IBrush)Application.Current!.FindResource("BMWAccentBrush")!;

        panel.Children.Add(new TextBlock
        {
            Text = $"{array.Name} • {array.Level}",
            HorizontalAlignment = HorizontalAlignment.Center,
            TextAlignment = TextAlignment.Center,
            FontSize = 20,
            FontWeight = FontWeight.Bold,
            Foreground = textBrush,
            Margin = new Thickness(0, 0, 0, 4)
        });

        panel.Children.Add(new TextBlock
        {
            Text = $"State: {array.State}",
            HorizontalAlignment = HorizontalAlignment.Center,
            TextAlignment = TextAlignment.Center,
            FontSize = 13,
            Foreground = accentBrush,
            Margin = new Thickness(0, 0, 0, 8)
        });

        panel.Children.Add(BuildMountOptions(array));

        foreach (var disk in array.Disks)
            panel.Children.Add(BuildDiskCard(array, disk));

        return new Border
        {
            Background = (IBrush)Application.Current!.FindResource("BMWSurfaceElevatedBrush")!,
            CornerRadius = ExpandedRadius,
            Padding = ExpandedPadding,
            Margin = ExpandedMargin,
            Child = panel
        };
    }

    
    private Control BuildMountOptions(RaidArrayInfo array)
{
    var cfg = ArrayConfigService.Load(array.BaseName);
    var mountPoint = MountOptionsService.EffectiveArrayMountPoint(array.Name, cfg.MountPoint);

    var isMounted = MountService.IsMounted(mountPoint);

    var panel = new StackPanel
    {
        Spacing = 12,
        Margin = new Thickness(0, 0, 0, 10)
    };

    var buttonsRow = new StackPanel
    {
        Orientation = Orientation.Horizontal,
        Spacing = 10,
        HorizontalAlignment = HorizontalAlignment.Right
    };

    var btnMount = new Button
    {
        Content = isMounted ? "Unmount" : "Mount",
        HorizontalContentAlignment = HorizontalAlignment.Center,
        VerticalContentAlignment = VerticalAlignment.Center,
        Classes = { "PrimaryButton" },
        Width = 100
    };

    btnMount.Click += async (_, _) =>
    {
        try
        {
            if (MountService.IsMounted(mountPoint))
            {
                MountService.Unmount(mountPoint);
            }
            else
            {
                if (!MountService.Mount(array.Path, mountPoint, cfg))
                    await ShowInfo("Error", $"No se pudo montar {array.Path} en {mountPoint}.");
            }

            BuildUI();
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
        Width = 90,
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

    panel.Children.Add(new TextBlock
    {
        Text = $"Mount Path: {mountPoint}",
        FontSize = 14,
        HorizontalAlignment = HorizontalAlignment.Left,
        Foreground = (IBrush)Application.Current!.FindResource("BMWTextDimBrush")!
    });

    return panel;
}

    
    
    
    private Border BuildDiskCard(RaidArrayInfo array, RaidDiskInfo disk)
    {
        var icon = LoadImage(disk.Icon, 72);
        icon.Margin = new Thickness(2);

        var textBrush = (IBrush)Application.Current!.FindResource("BMWTextBrush")!;
        var dimBrush = (IBrush)Application.Current!.FindResource("BMWTextDimBrush")!;

        var name = new TextBlock
        {
            Text = disk.Name,
            FontSize = 17,
            Foreground = textBrush
        };

        var model = new TextBlock
        {
            Text = $"Model: {disk.Model}",
            FontSize = 14,
            Foreground = dimBrush
        };

        var size = new TextBlock
        {
            Text = $"Size: {disk.Size}",
            FontSize = 14,
            Foreground = dimBrush
        };

        var role = new TextBlock
        {
            Text = $"RAID Role: {disk.RaidMembership}",
            FontSize = 14,
            Foreground = dimBrush
        };

        var smart = new TextBlock
        {
            Text = $"SMART: {disk.State}",
            FontSize = 14,
            Foreground = dimBrush
        };

        var textStack = new StackPanel
        {
            Spacing = 2,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { name, model, size, role, smart }
        };

        var statusDot = BuildStatusDot(disk);

        var manageButton = new Button
        {
            Content = "More",
            
            Height = 32,
            Margin = new Thickness(10),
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

        var grid = new Grid
        {
            ColumnDefinitions =
            {
                new ColumnDefinition(GridLength.Auto),
                new ColumnDefinition(GridLength.Star),
                new ColumnDefinition(GridLength.Auto),
                new ColumnDefinition(GridLength.Auto)
            },
            VerticalAlignment = VerticalAlignment.Center
        };

        grid.Children.Add(icon);
        Grid.SetColumn(icon, 0);

        grid.Children.Add(textStack);
        Grid.SetColumn(textStack, 1);

        grid.Children.Add(manageButton);
        Grid.SetColumn(manageButton, 2);

        grid.Children.Add(statusDot);
        Grid.SetColumn(statusDot, 3);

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

    private ContextMenu BuildDiskMenu(RaidArrayInfo array, RaidDiskInfo disk)
    {
        var menu = new ContextMenu();

        // Siempre disponible
        menu.Items.Add(new MenuItem { Header = "SMART Info", Tag = "smart" });

        // RAID0 y Linear → NO permiten ninguna operación de gestión
        if (array.IsRaid0 || array.IsLinear)
        {
            // Solo SMART, nada más
            AttachMenuHandlers(menu, array, disk);
            return menu;
        }

        // --- A partir de aquí solo RAID1/5/6/10 ---

        // Mark as Faulty
        if (array.SupportsFaultyMark &&
            disk.RaidMembership is RaidMembership.Active or RaidMembership.Spare)
        {
            menu.Items.Add(new MenuItem { Header = "Mark as Faulty", Tag = "faulty" });
        }

        // Set as Spare
        if (array.SupportsSpare &&
            disk.RaidMembership == RaidMembership.Active)
        {
            menu.Items.Add(new MenuItem { Header = "Set as Spare", Tag = "spare" });
        }

        // Convert Spare → Active
        if (array.SupportsSpare &&
            disk.RaidMembership == RaidMembership.Spare)
        {
            menu.Items.Add(new MenuItem { Header = "Convert Spare to Active", Tag = "convert_spare" });
        }

        // Recover Faulty
        if (array.SupportsRecovery &&
            disk.RaidMembership == RaidMembership.Faulty)
        {
            menu.Items.Add(new MenuItem { Header = "Recover Faulty Disk", Tag = "recover_faulty" });
        }

        // Remove from Array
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
        DebugConsole.WriteLine("[RAIDVIEW] Attached → Auto-refresh iniciado");
        StartProgressAutoRefresh();
        
    }

    private void OnDetached(object? sender, VisualTreeAttachmentEventArgs e)
    {
        DebugConsole.WriteLine("[RAIDVIEW] Detached → Auto-refresh detenido");
        StopProgressAutoRefresh();
        
    }

    
    
    // ----------------- BOTONES Y ACCIONES RAID -----------------

    private async void OnAssembleArraysClicked(object? sender, RoutedEventArgs e)
    {
        var service = RaidService.Instance;
        var parent = GetWindow();

        var loading = new LoadingDialog("Assembling arrays...");
        loading.Show(parent);

        await Task.Delay(50);

        var ok = await Task.Run(() => service.AutoAssemble());

        loading.Close();

        if (!ok)
        {
            NotificadorLinux.Enviar("Error assembling arrays.", 6000, "critical");
            await ShowInfo("Error", "Could not assemble stopped arrays.");
            return;
        }

        await ShowInfo("Success", "Arrays assembled correctly.");
        BtnRefreshArrays.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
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

    
    private async Task<bool> CreateRealArray(CreateArrayResult result)
    {
        var service = RaidService.Instance;

        try
        {
            // Ejecutar mdadm en segundo plano
            var ok = await Task.Run(() =>
                service.CreateArray(result.Level, result.Disks, result.FriendlyName)
            );

            if (!ok)
            {
                DebugConsole.WriteLine("[REAL] ERROR: mdadm no pudo crear el array.");
                return false;
            }

            DebugConsole.WriteLine("[REAL] Array creado correctamente. Cargando RAID...");
            await LoadRaidAsync(true);

            return true;
        }
        catch (Exception ex)
        {
            DebugConsole.WriteLine("[REAL] EXCEPCIÓN al crear array:");
            DebugConsole.WriteLine(ex.ToString());
            return false;
        }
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
            _selectedArray = null;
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

        await LoadRaidAsync();
    }

    private Window GetWindow()
    {
        return (Window)VisualRoot!;
    }

    private async void OnRefreshArraysClicked(object? sender, RoutedEventArgs e)
    {
        BtnDeleteArray.IsEnabled = false;
        BtnConfigArrays.IsEnabled = false;
        BtnInitialize.IsEnabled = false;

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

                var arraysTask = service.GetArraysAsync();
                var disksTask = service.GetAllDisksAsync();

                await Task.WhenAll(arraysTask, disksTask);

                return (await arraysTask ?? new List<RaidArrayInfo>(),
                    await disksTask ?? new List<RaidDiskInfo>());
            });

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                // ============================================================
                //  ACTUALIZAR PERSISTENCIA DESPUÉS DE CARGAR LOS ARRAYS
                // ============================================================
                foreach (var arr in arrays)
                    arr.PersistMount = RaidService.Instance.IsPersisted(arr);

                // ============================================================
                //  RESTO DE TU LÓGICA ORIGINAL (SIN CAMBIOS)
                // ============================================================
                SetArrays(arrays);
                BuildUI();

                if (afterCreate && arrays.Count > 0)
                {
                    var last = arrays.Last();
                    last.IsExpanded = true;
                }

                if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
                    (desktop.MainWindow as MainWindow)?.UpdateStatus("RAID information refreshed.");
            });
        }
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

            _ =>
                "avares://RAID-Util/Assets/Icons/array-caution.png"
        };
    }
 
    private async void OnMoreMenuClick(RaidArrayInfo array, string? action)
{
    var service = RaidService.Instance;

    if (array == null)
    {
        await ShowConfirm("Error", "Array not found.");
        return;
    }

    var act = action?.Trim().ToLowerInvariant() ?? "";

    bool isRaid0 = array.Level.Equals("raid0", StringComparison.OrdinalIgnoreCase);
    bool isLinear = array.Level.Equals("linear", StringComparison.OrdinalIgnoreCase);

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
            // ============================================================
            // NUEVA OPCIÓN: Persistencia de montaje (NO monta/desmonta)
            // ============================================================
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
                            NotificadorLinux.Enviar("Persistent mount removed.", 6000, "info");
                            await RefreshArraysAsync();
                        }
                    }
                }

                break;
            }

           // ============================================================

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

                array.State = RaidArrayState.Resync;
                array.RebuildProgress = 0;
                array.RebuildETA = "N/A";
                UpdateArrayCardProgress(array);

                await service.StartArrayResyncAsync(array.Name);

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
                var (ok, msg) = await service.StopArraySafeAsync(array.Name);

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

                // El reshape puede tardar horas: no bloquear la UI. Al terminar
                // se redimensiona el filesystem y se refresca la vista.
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

    private List<RaidDiskInfo> GetDisksForArray(RaidArrayInfo array, List<RaidDiskInfo> allDisks)
    {
        if (array == null)
            return new List<RaidDiskInfo>();

        var baseName = array.BaseName;

        var disks = allDisks
            .Where(d =>
                d.ArrayName != null &&
                d.ArrayName.Equals(baseName, StringComparison.OrdinalIgnoreCase))
            .ToList();

        return disks;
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
//Este esta bien asi