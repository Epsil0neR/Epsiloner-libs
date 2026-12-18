using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

namespace Epsiloner.WinUi.Services;

/// <summary>
/// Low-level keyboard hook service that catches all keyboard input even in other apps while running.
/// </summary>
public sealed class KeyboardHookService : IDisposable
{
    private const int WH_KEYBOARD_LL = 13;
    private const int WM_KEYDOWN = 0x0100;
    private const int WM_KEYUP = 0x0101;
    private const int WM_SYSKEYDOWN = 0x0104;
    private const int WM_SYSKEYUP = 0x0105;
    private const int WM_QUIT = 0x0012;
    private const int WM_APP = 0x8000;
    private const int WM_APP_ADD_HOOK = WM_APP + 1;
    private const int WM_APP_REMOVE_HOOK = WM_APP + 2;
    private const int WM_APP_REHOOK = WM_APP + 3;
    private const int PM_NOREMOVE = 0x0000;

    private readonly object _syncRoot = new();
    private readonly ManualResetEventSlim _hookThreadReady = new(false);
    private IntPtr _hookId;
    private readonly user32dll.LowLevelKeyboardProc _hookHandler;
    private readonly TimeSpan _hookStaleAfter;
    private readonly TimeSpan _hookWatchdogInterval;
    private readonly Timer _hookWatchdogTimer;
    private Thread? _hookThread;
    private Exception? _hookThreadException;
    private uint _hookThreadId;
    private long _lastHookCallbackTimestamp;
    private bool _hookRequested;
    private volatile bool _disposed;

    public event EventHandler<KeyboardHookServiceEventArgs>? KeyDown;
    public event EventHandler<KeyboardHookServiceEventArgs>? KeyUp;

    public bool IsHookAdded
    {
        get
        {
            lock (_syncRoot)
                return _hookId != IntPtr.Zero;
        }
    }

    public KeyboardHookService(TimeSpan? hookStaleAfter = null, TimeSpan? hookWatchdogInterval = null)
    {
        _hookHandler = HookCallback;
        _hookStaleAfter = hookStaleAfter ?? TimeSpan.FromMinutes(5);
        _hookWatchdogInterval = hookWatchdogInterval ?? TimeSpan.FromSeconds(30);
        Interlocked.Exchange(ref _lastHookCallbackTimestamp, Stopwatch.GetTimestamp());

        AddHook();
        _hookWatchdogTimer = new(WatchdogHook, null, _hookWatchdogInterval, _hookWatchdogInterval);
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        _hookWatchdogTimer.Dispose();

        lock (_syncRoot)
            _hookRequested = false;

        if (_hookThreadId != 0)
            user32dll.PostThreadMessage(_hookThreadId, WM_QUIT, IntPtr.Zero, IntPtr.Zero);

        if (_hookThread is not null && _hookThread != Thread.CurrentThread)
            _hookThread.Join(TimeSpan.FromSeconds(2));

        _hookThreadReady.Dispose();
    }

    /// <summary>
    /// Removes hook (in case when it exists) and hooks again.
    /// </summary>
    public void ReHook()
    {
        ThrowIfDisposed();

        lock (_syncRoot)
            _hookRequested = true;

        EnsureHookThread();
        PostHookThreadMessage(WM_APP_REHOOK);
    }

    private void AddHook()
    {
        ThrowIfDisposed();

        lock (_syncRoot)
            _hookRequested = true;

        EnsureHookThread();
        PostHookThreadMessage(WM_APP_ADD_HOOK);
    }

    public void RemoveHook()
    {
        lock (_syncRoot)
            _hookRequested = false;

        if (_disposed)
            return;

        EnsureHookThread();
        PostHookThreadMessage(WM_APP_REMOVE_HOOK);
    }

    private void EnsureHookThread()
    {
        lock (_syncRoot)
        {
            if (_hookThread is { IsAlive: true })
                return;

            _hookThreadReady.Reset();
            _hookThreadException = null;
            _hookThread = new(HookThreadLoop)
            {
                IsBackground = true,
                Name = nameof(KeyboardHookService)
            };
            _hookThread.Start();
        }

        _hookThreadReady.Wait();

        if (_hookThreadException is not null)
            throw new InvalidOperationException("Failed to start keyboard hook thread.", _hookThreadException);
    }

    private void HookThreadLoop()
    {
        _hookThreadId = user32dll.GetCurrentThreadId();

        // Force Windows to create this thread's message queue before other threads post to it.
        user32dll.PeekMessage(out _, IntPtr.Zero, 0, 0, PM_NOREMOVE);

        try
        {
            if (IsHookRequested())
                AddHookOnHookThread();
        }
        catch (Exception ex)
        {
            _hookThreadException = ex;
            _hookThreadReady.Set();
            RemoveHookOnHookThread();

            lock (_syncRoot)
                _hookThreadId = 0;

            return;
        }

        _hookThreadReady.Set();

        while (user32dll.GetMessage(out var message, IntPtr.Zero, 0, 0) > 0)
        {
            try
            {
                switch (message.message)
                {
                    case WM_APP_ADD_HOOK:
                        if (IsHookRequested())
                            AddHookOnHookThread();
                        break;

                    case WM_APP_REMOVE_HOOK:
                        RemoveHookOnHookThread();
                        break;

                    case WM_APP_REHOOK:
                        if (IsHookRequested())
                        {
                            RemoveHookOnHookThread();
                            AddHookOnHookThread();
                        }
                        break;

                    default:
                        user32dll.TranslateMessage(ref message);
                        user32dll.DispatchMessage(ref message);
                        break;
                }
            }
            catch (Exception ex)
            {
                _hookThreadException = ex;
            }
        }

        RemoveHookOnHookThread();

        lock (_syncRoot)
            _hookThreadId = 0;
    }

    private void AddHookOnHookThread()
    {
        lock (_syncRoot)
        {
            if (_hookId != IntPtr.Zero)
                return;

            _hookId = SetHook(_hookHandler);

            if (_hookId == IntPtr.Zero)
                throw new InvalidOperationException($"Failed to install keyboard hook. Win32 error: {Marshal.GetLastWin32Error()}");

            Interlocked.Exchange(ref _lastHookCallbackTimestamp, Stopwatch.GetTimestamp());
        }
    }

    private void RemoveHookOnHookThread()
    {
        lock (_syncRoot)
        {
            if (_hookId == IntPtr.Zero)
                return;

            user32dll.UnhookWindowsHookEx(_hookId);
            _hookId = IntPtr.Zero;
        }
    }

    private bool IsHookRequested()
    {
        lock (_syncRoot)
            return _hookRequested;
    }

    private void PostHookThreadMessage(uint message)
    {
        if (_hookThreadId == 0)
            return;

        if (!user32dll.PostThreadMessage(_hookThreadId, message, IntPtr.Zero, IntPtr.Zero))
            throw new InvalidOperationException($"Failed to post message to keyboard hook thread. Win32 error: {Marshal.GetLastWin32Error()}");
    }

    private void WatchdogHook(object? state)
    {
        if (_disposed || !IsHookRequested())
            return;

        if (IsHookAdded && Stopwatch.GetElapsedTime(Interlocked.Read(ref _lastHookCallbackTimestamp)) < _hookStaleAfter)
            return;

        try
        {
            ReHook();
        }
        catch
        {
            // Timer callbacks cannot surface failures to callers; the next tick will try again.
        }
    }

    private void ThrowIfDisposed()
    {
        if (_disposed)
            throw new ObjectDisposedException(nameof(KeyboardHookService));
    }

    private static IntPtr SetHook(user32dll.LowLevelKeyboardProc proc)
    {
        using var curProcess = Process.GetCurrentProcess();
        using var curModule = curProcess.MainModule!;

        return user32dll.SetWindowsHookEx(WH_KEYBOARD_LL, proc, user32dll.GetModuleHandle(curModule.ModuleName!), 0);
    }

    private IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode < 0)
            return user32dll.CallNextHookEx(_hookId, nCode, wParam, lParam);

        Interlocked.Exchange(ref _lastHookCallbackTimestamp, Stopwatch.GetTimestamp());

        switch (wParam.ToInt32())
        {
            case WM_KEYDOWN:
            case WM_SYSKEYDOWN:
            {
                var vkCode = Marshal.ReadInt32(lParam);
                KeyDown?.Invoke(this, new(vkCode));
                break;
            }
            case WM_KEYUP:
            case WM_SYSKEYUP:
            {
                var vkCode = Marshal.ReadInt32(lParam);
                KeyUp?.Invoke(this, new(vkCode));
                break;
            }
        }

        return user32dll.CallNextHookEx(_hookId, nCode, wParam, lParam);
    }
}