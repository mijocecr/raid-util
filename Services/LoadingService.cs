using System;
using Avalonia.Controls;
using Avalonia.Threading;
using RAID_Util.Views;

namespace RAID_Util.Services;

/// <summary>
/// Diálogo de carga único y compartido. El diálogo permanece abierto mientras
/// haya scopes activos: antes, un scope anidado cerraba el diálogo que aún
/// necesitaba la operación exterior.
/// </summary>
public static class LoadingService
{
    private static readonly object Sync = new();
    private static LoadingDialog? _dialog;
    private static int _references;

    public static IDisposable Show(string message, Window? owner = null)
    {
        OnUiThread(() =>
        {
            lock (Sync)
            {
                if (_dialog == null)
                {
                    var dialog = new LoadingDialog(message);
                    try
                    {
                        if (owner != null)
                            dialog.Show(owner);
                        else
                            dialog.Show();
                    }
                    catch
                    {
                        dialog.Close();
                        throw;
                    }
                    _dialog = dialog;
                }

                _dialog.SetMessage(message);

                // La referencia se toma solo después de que el diálogo sea
                // usable: una excepción antes de este punto no debe filtrar
                // una referencia permanente.
                _references++;
            }
        });

        return new LoadingScope(Release);
    }

    /// <summary>Actualiza el texto sin abrir otro diálogo ni cerrar el activo.</summary>
    public static void Update(string message) => OnUiThread(() =>
    {
        lock (Sync)
            _dialog?.SetMessage(message);
    });

    /// <summary>Cierra manualmente el diálogo activo.</summary>
    public static void Hide() => OnUiThread(() =>
    {
        lock (Sync)
        {
            _dialog?.Close();
            _dialog = null;
            _references = 0;
        }
    });

    private static void Release() => OnUiThread(() =>
    {
        lock (Sync)
        {
            if (_references > 0)
                _references--;

            if (_references > 0)
                return;

            _dialog?.Close();
            _dialog = null;
        }
    });

    /// <summary>
    /// Crear, mostrar y mutar ventanas solo es seguro en el dispatcher de
    /// Avalonia. Los llamadores pueden estar en un worker; centralizarlo aquí
    /// evita que un futuro ConfigureAwait(false) mute controles fuera de la UI.
    /// </summary>
    private static void OnUiThread(Action action)
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            action();
            return;
        }

        Dispatcher.UIThread.InvokeAsync(action).GetAwaiter().GetResult();
    }
}
