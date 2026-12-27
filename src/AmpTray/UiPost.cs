using System;
using System.Threading;
using System.Windows.Threading;

namespace AmpTray;

/// <summary>
/// Hands one action to the UI thread from any thread, at most one waiting at a time: however often
/// a background reader reports while the UI is busy, the UI runs the action once and reads the
/// latest value then.
/// </summary>
internal sealed class UiPost
{
    private readonly Dispatcher _dispatcher;
    private readonly Action _action;
    private int _waiting;

    public UiPost(Dispatcher dispatcher, Action action)
    {
        _dispatcher = dispatcher;
        _action = action;
    }

    public void Post()
    {
        if (_dispatcher.HasShutdownStarted || Interlocked.Exchange(ref _waiting, 1) != 0) return;
        try
        {
            _dispatcher.BeginInvoke(() =>
            {
                Volatile.Write(ref _waiting, 0);
                _action();
            });
        }
        catch
        {
            Volatile.Write(ref _waiting, 0); // the dispatcher is going away
        }
    }
}
