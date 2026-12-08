using System;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Controls.ApplicationLifetimes;
using RAID_Util.Services;

namespace RAID_Util.Views
{
    public partial class PasswordDialog : Window
    {
        private bool _closeApp = true;

        public PasswordDialog()
        {
            LogService.Debug("[PWD_DIALOG] Initializing password dialog.");

            InitializeComponent();
            this.WindowStartupLocation = WindowStartupLocation.CenterScreen;

            this.Closed += (s, e) =>
            {
                LogService.Debug($"[PWD_DIALOG] Closed → closeApp={_closeApp}");

                if (_closeApp)
                {
                    LogService.Info("[PWD_DIALOG] Closing application because the dialog was closed.");

                    var lifetime = Avalonia.Application.Current?.ApplicationLifetime
                        as IClassicDesktopStyleApplicationLifetime;

                    lifetime?.Shutdown();
                }
            };
        }

        private void OnAccept(object? sender, RoutedEventArgs e)
        {
            string pass = PwdBox.Text ?? "";

            if (string.IsNullOrWhiteSpace(pass))
            {
                LogService.Debug("[PWD_DIALOG] Empty password, showing error.");
                ShowError("Password cannot be empty.");
                return;
            }

            LogService.Info("[PWD_DIALOG] Password accepted by the user.");

            _closeApp = false;
            Close(pass);
        }

        private void OnCancel(object? sender, RoutedEventArgs e)
        {
            LogService.Info("[PWD_DIALOG] Cancelled by the user. Closing application.");
            _closeApp = true;
            Close(null);
        }

        private void OnClose(object? sender, RoutedEventArgs e)
        {
            LogService.Info("[PWD_DIALOG] Close button pressed. Closing application.");
            _closeApp = true;
            Close(null);
        }

        private void OnPasswordKeyDown(object? sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter)
            {
                LogService.Debug("[PWD_DIALOG] Enter pressed → accept.");
                OnAccept(sender, e);
            }
            else if (e.Key == Key.Escape)
            {
                LogService.Debug("[PWD_DIALOG] Escape pressed → cancel.");
                OnCancel(sender, e);
            }
        }

        private void ShowError(string message)
        {
            LogService.Debug($"[PWD_DIALOG] Error shown: {message}");

            ErrorText.Text = message;
            ErrorText.IsVisible = true;

            PwdBox.Text = "";
            PwdBox.Focus();
        }
    }
}
