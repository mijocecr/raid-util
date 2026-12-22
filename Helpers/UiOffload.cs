using System;
using System.Threading.Tasks;

namespace RAID_Util.Helpers;

/// <summary>
/// Single place where UI handlers send blocking work to a worker thread.
///
/// Keeping these wrappers centralised makes the intent explicit at each call
/// site and lets the regression tests simulate a frozen dispatcher: no work
/// may run on the caller's SynchronizationContext.
/// </summary>
internal static class UiOffload
{
    internal static Task<T> RunAsync<T>(Func<Task<T>> work) => Task.Run(work);

    internal static Task RunAsync(Func<Task> work) => Task.Run(work);

    internal static Task<T> RunAsync<T>(Func<T> work) => Task.Run(work);
}
