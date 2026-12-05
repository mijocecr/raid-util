using Avalonia.Controls;
using Avalonia.Threading;
using RAID_Util.Helpers;
using System;
using System.IO;

namespace RAID_Util.Views
{
    public partial class RebuildDialog : Window
    {
        private readonly string _arrayName;
        private readonly DispatcherTimer _timer;
        private readonly DateTime _openedAt = DateTime.UtcNow;

        public RebuildDialog(string arrayName)
        {
            InitializeComponent();

            _arrayName = arrayName;
            TitleText.Text = $"Rebuilding {arrayName}";

            CloseButton.Click += (_, __) => Close();

            _timer = new DispatcherTimer
            {
                Interval = TimeSpan.FromSeconds(1)
            };
            _timer.Tick += (_, __) => UpdateStatus();
            _timer.Start();

            UpdateStatus();
        }

        private void UpdateStatus()
        {
            try
            {
                if (!File.Exists("/proc/mdstat"))
                    return;

                var mdstat = File.ReadAllText("/proc/mdstat");
                var progress = MdstatParser.GetProgressInfo(mdstat, _arrayName);

                if (progress is null)
                {
                    // Al arrancar puede pasar un segundo hasta que mdstat
                    // publica la operación; no cerrar en esa ventana.
                    if (DateTime.UtcNow - _openedAt < TimeSpan.FromSeconds(10))
                        return;

                    _timer.Stop();
                    Close();
                    return;
                }

                TitleText.Text = $"{progress.Label} {_arrayName}";

                ProgressBar.IsIndeterminate = progress.IsPending;
                ProgressBar.Value = progress.Percent;

                var blocks = ProgressFormat.Blocks(progress.CompletedBlocks, progress.TotalBlocks);

                PercentText.Text = progress.IsPending
                    ? "Waiting to start..."
                    : string.IsNullOrWhiteSpace(blocks)
                        ? ProgressFormat.Percent(progress.Percent)
                        : $"{ProgressFormat.Percent(progress.Percent)} — {blocks}";

                SpeedText.Text = $"Speed: {progress.SpeedText}";
                EtaText.Text = $"ETA: {progress.EtaText}";
            }
            catch (Exception ex)
            {
                DebugConsole.WriteLine($"[REBUILD] Could not update progress: {ex.Message}");
            }
        }
    }
}
