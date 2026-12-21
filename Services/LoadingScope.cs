using System;
using System.Threading;

namespace RAID_Util.Services;

public class LoadingScope : IDisposable
{
    private Action? _onDispose;

    public LoadingScope(Action onDispose)
    {
        _onDispose = onDispose;
    }

    public void Dispose()
    {
        // Un scope puede liberarse desde varias rutas (cancelación y finally):
        // liberar dos veces cerraría un diálogo que otro scope está usando.
        Interlocked.Exchange(ref _onDispose, null)?.Invoke();
    }
}
