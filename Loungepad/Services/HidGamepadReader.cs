using System.Runtime.InteropServices;
using System.Text;
using Loungepad.Interop;

namespace Loungepad.Services;

/// <summary>
/// The latest reading from a HID pad, already in XInput's shape so the rest of the gamepad
/// service does not have to know which kind of controller it is holding.
/// </summary>
/// <param name="Present">At least one HID pad is attached, whether or not it has said anything yet.</param>
/// <param name="Layout">"playstation", "switch", "steam", "generic", or "xbox" for an Xbox pad read over
/// HID (the agent's Winlogon worker only): which glyphs the UI should draw.</param>
/// <param name="Name">The product string, for the log and the toast.</param>
/// <param name="InstanceId">The device node, so the Bluetooth battery lookup can find the pad's own radio.</param>
/// <param name="Seq">Bumped on every parsed report, so a reader can tell a fresh reading from a repeat.</param>
/// <param name="TouchDx">Finger travel on the touchpad since the last snapshot, in pad units (1920 across). Drained by the read.</param>
/// <param name="TouchSpread">How much further apart two fingers got since the last snapshot, in pad units. Drained by the read.</param>
/// <param name="TouchFingers">Fingers on the touchpad right now, 0 to 2.</param>
/// <param name="TouchClick">The touchpad is pressed down.</param>
/// <param name="Battery">Charge in percent, from a pad that puts it in its own reports (a Steam
/// Controller); null for every other, whose charge is looked up elsewhere (ControllerBattery).</param>
/// <param name="Charging">On the cable, by the same report.</param>
internal readonly record struct HidPadSnapshot(bool Present, string Layout, string Name, string? InstanceId,
    NativeMethods.XINPUT_GAMEPAD Pad, long Seq, int TouchDx, int TouchDy, double TouchSpread, int TouchFingers, bool TouchClick,
    int? Battery = null, bool Charging = false);

/// <summary>What one report said about the touchpad: the fingers' travel since the previous report
/// (their average), how much further apart two of them got, how many there are, and the click.</summary>
internal readonly record struct TouchSample(int Dx, int Dy, double Spread, int Fingers, bool Click);

/// <summary>
/// Reads the gamepads XInput cannot see -- a DualSense, a Switch Pro controller, any generic
/// HID pad -- and turns their reports into XINPUT_GAMEPAD, so GamepadService runs one loop over
/// every kind of controller.
///
/// Raw Input rather than Windows.Gaming.Input, for one reason: RIDEV_INPUTSINK. The launcher
/// is read while a game holds the foreground -- the menu combo, the keyboard toggle and the
/// screenshot key all have to work from inside a game -- and Raw Input is the API that promises
/// delivery to a window that is not in front. The reports arrive on the window's thread as
/// WM_INPUT and are parsed there with hid.dll, which knows the report layout from the device's
/// own descriptor; the gamepad thread only ever reads the finished snapshot.
///
/// Xbox pads also appear here as HID devices, marked with "IG_" in their path. Those are left to
/// XInput, which has the Guide button and the battery; everything else is ours.
///
/// A Steam Controller is not a gamepad to Windows at all: a mouse, a keyboard and a vendor-defined
/// collection its real reports arrive on. It is always read directly, on a thread per slot of its
/// puck (QuietReader), never through Raw Input: registering for the vendor page would bring in
/// every other device that uses it, and count the pad's 265 reports a second as user input.
/// </summary>
internal sealed class HidGamepadReader : IDisposable
{
    private readonly object _lock = new();
    private readonly Dictionary<IntPtr, HidPad> _pads = new();
    private HidPad? _last;
    private long _seq;
    private byte[] _buffer = new byte[512];
    private byte[] _report = new byte[64];
    private ushort[] _usages = new ushort[64];
    private bool _registered;
    private bool _quiet;
    private IntPtr _hwnd;
    /// <summary>Read Xbox pads (the "IG_" HID devices) as well. Off for the launcher, which has
    /// them from XInput; on for the input agent's Winlogon worker, where XInput goes blank behind
    /// a locked session (the sign-in screen). Their reports come only through Raw Input: a direct
    /// ReadFile on the IG_ device opens and never returns one (fourteen minutes of use, Oct 9
    /// 2026), so this needs <see cref="ReadXboxThroughRawInput"/> as well. Set before the first
    /// device refresh.</summary>
    public bool IncludeXbox { get; set; }
    private bool _xboxRaw;
    private bool ThroughRawInput(HidPad pad) => _xboxRaw && pad.Layout == "xbox";

    /// <summary>
    /// Xbox pads through Raw Input on this window, whether or not the reader is quiet: the
    /// registration stays up in quiet mode and the direct readers are started for the other pads
    /// only. Call before SetQuiet(true), on the window's thread. While the registration is held
    /// Windows counts every registered pad's reports as user input (see SetQuiet), which the
    /// Winlogon worker accepts for the sign-in screen's sake.
    /// </summary>
    public void ReadXboxThroughRawInput(IntPtr hwnd)
    {
        IncludeXbox = true;
        _xboxRaw = true;
        Register(hwnd);
    }
    /// <summary>Pads read through a file handle on a thread of their own: every pad while quiet,
    /// and a Steam Controller always.</summary>
    private readonly List<QuietReader> _quietReaders = new();
    private bool _steamOnly;
    /// <summary>Paths whose open failure has been logged: a Steam Controller's slot is tried again
    /// on every refresh, once a second in the agent.</summary>
    private readonly HashSet<string> _refused = new();
    private volatile bool _holdSteamPads;

    /// <summary>
    /// Keep a Steam Controller from being a mouse and a keyboard of its own. Left alone the pad
    /// moves the pointer, clicks and types arrow keys by itself ("lizard mode"), which beside this
    /// program's own mapping is everything done twice. Whoever is mapping the pad holds this on;
    /// off gives the pad its own behaviour back in about ten seconds, which is all a game that
    /// does not know the pad would ever get from it. The pad's watchdog also takes it back by
    /// itself when the holding stops, so a crash cannot leave the pad dead.
    /// </summary>
    public bool HoldSteamPads { get => _holdSteamPads; set => _holdSteamPads = value; }

    /// <summary>
    /// Read Steam Controllers and nothing else, with no Raw Input registration: the launcher beside
    /// an input service from before it knew them (up to 1.12.1), which reads every other pad.
    /// </summary>
    public void ReadSteamPadsOnly()
    {
        _steamOnly = true;
        RefreshDirectDevices();
    }

    /// <summary>A pad arrived or left. Raised on the window thread.</summary>
    public event Action<string, string, bool>? PadChanged;
    /// <summary>Every Raw Input report as it is parsed (the pad, the report bytes, their length,
    /// whether the parse accepted it, and the state it gave), for the probes that take a pad's
    /// map from the device instead of a table. Null in production.</summary>
    public Action<HidPad, byte[], uint, bool, NativeMethods.XINPUT_GAMEPAD>? ReportTrace;
    /// <summary>Each pad's descriptor as the reader parsed it, for the probes.</summary>
    public IReadOnlyList<string> DescribeCaps()
    {
        lock (_lock) return _pads.Values.Select(p => $"{p.Name}: {p.DescribeCaps()}").ToList();
    }

    // Must be called on the registration's window thread, after polling has stopped.
    public void Dispose()
    {
        Unregister();
        foreach (var reader in _quietReaders) reader.Stop();
        _quietReaders.Clear();
        lock (_lock)
        {
            foreach (var pad in _pads.Values) pad.Dispose();
            _pads.Clear();
            _last = null;
        }
        _hwnd = IntPtr.Zero;
        _quiet = false;
        _steamOnly = false;
    }

    /// <summary>
    /// Ask for every joystick and gamepad's reports, wherever the input focus is, plus a note
    /// when one is plugged in or unplugged. Must be called on the thread that owns the window.
    /// </summary>
    public void Register(IntPtr hwnd)
    {
        if (_registered) return;
        _hwnd = hwnd;
        var devices = new[]
        {
            new HidNative.RAWINPUTDEVICE { usUsagePage = HidNative.USAGE_PAGE_GENERIC, usUsage = HidNative.USAGE_JOYSTICK,
                dwFlags = HidNative.RIDEV_INPUTSINK | HidNative.RIDEV_DEVNOTIFY, hwndTarget = hwnd },
            new HidNative.RAWINPUTDEVICE { usUsagePage = HidNative.USAGE_PAGE_GENERIC, usUsage = HidNative.USAGE_GAMEPAD,
                dwFlags = HidNative.RIDEV_INPUTSINK | HidNative.RIDEV_DEVNOTIFY, hwndTarget = hwnd },
        };
        if (!HidNative.RegisterRawInputDevices(devices, (uint)devices.Length, (uint)Marshal.SizeOf<HidNative.RAWINPUTDEVICE>()))
        {
            InputLog.Info($"HID pads: RegisterRawInputDevices failed ({Marshal.GetLastWin32Error()})");
            return;
        }
        _registered = true;

        // Pads already attached at start never announce themselves, so walk the list once.
        uint n = 0;
        if (HidNative.GetRawInputDeviceList(null, ref n, (uint)Marshal.SizeOf<HidNative.RAWINPUTDEVICELIST>()) != 0 || n == 0) return;
        var list = new HidNative.RAWINPUTDEVICELIST[n];
        n = HidNative.GetRawInputDeviceList(list, ref n, (uint)Marshal.SizeOf<HidNative.RAWINPUTDEVICELIST>());
        if (n == unchecked((uint)-1)) return;
        for (int i = 0; i < n; i++)
            if (list[i].dwType == HidNative.RIM_TYPEHID) TryAdd(list[i].hDevice);
    }

    /// <summary>WM_INPUT_DEVICE_CHANGE: a HID device arrived (wParam 1) or left (2).</summary>
    public void OnDeviceChange(IntPtr wParam, IntPtr lParam)
    {
        if (!_registered && !_quiet) return;
        if (wParam.ToInt64() == HidNative.GIDC_ARRIVAL) TryAdd(lParam);
        else if (wParam.ToInt64() == HidNative.GIDC_REMOVAL) Remove(lParam);
    }

    private void Remove(IntPtr hDevice)
    {
        HidPad? gone;
        lock (_lock)
        {
            if (!_pads.Remove(hDevice, out gone)) return;
            if (_last == gone) _last = null;
            Reconcile();
        }
        foreach (var reader in _quietReaders.Where(r => r.Pad == gone).ToArray())
        {
            reader.Stop();
            _quietReaders.Remove(reader);
        }
        gone.Dispose();
        if (!gone.Live) return;   // an empty slot of a Steam Controller's puck was never a pad
        InputLog.Info($"HID pad removed: {gone.Name}");
        PadChanged?.Invoke(gone.Layout, gone.Name, false);
    }

    /// <summary>
    /// Resting: let go of the Raw Input registration and read the pads directly instead.
    ///
    /// While a window holds a Raw Input registration for gamepads with INPUTSINK, Windows counts
    /// every report those pads send as user input -- and a DualSense streams one every 4 ms
    /// whether or not anyone is touching it. Measured here (Oct 2026): GetLastInputInfo pinned at
    /// zero the moment a probe registered, climbing again the moment it unregistered; and a display
    /// turned off while the registration was held was turned back on by Windows within ONE
    /// millisecond. So resting cannot keep the screen dark with the registration up, and Windows'
    /// own idle timers never run while the launcher is open with a Sony pad attached.
    ///
    /// Quiet mode drops the registration (RIDEV_REMOVE) and reads each known pad's reports through
    /// a plain ReadFile on its device path from a thread of its own -- the HID class driver hands
    /// every reader its own copy of the input reports, and a read through a file handle is not
    /// input as far as Windows is concerned. The reports go through the same Parse into the same
    /// state, so GamepadService's loop sees a press exactly as before and nothing else changes.
    /// Leaving quiet mode stops the threads and registers again. Both on the window thread.
    /// </summary>
    public void SetQuiet(bool quiet)
    {
        if (quiet == _quiet) return;
        _quiet = quiet;
        if (quiet)
        {
            if (!_xboxRaw) Unregister();

            List<HidPad> pads;
            lock (_lock) pads = _pads.Values.Where(p => !p.Direct && !ThroughRawInput(p)).ToList();
            foreach (var pad in pads) _quietReaders.Add(new QuietReader(this, pad));
            InputLog.Info($"HID pads: quiet mode, reading {pads.Count} pad(s) directly{(_xboxRaw ? ", Xbox pads through Raw Input" : "")}");
        }
        else
        {
            foreach (var r in _quietReaders.Where(r => !r.Pad.Direct).ToArray())
            {
                r.Stop();
                _quietReaders.Remove(r);
            }
            if (_hwnd != IntPtr.Zero) Register(_hwnd);
            InputLog.Info("HID pads: Raw Input registration back");
        }
    }

    private void Unregister()
    {
        if (!_registered) return;
        var remove = new[]
        {
            new HidNative.RAWINPUTDEVICE { usUsagePage = HidNative.USAGE_PAGE_GENERIC, usUsage = HidNative.USAGE_JOYSTICK, dwFlags = HidNative.RIDEV_REMOVE },
            new HidNative.RAWINPUTDEVICE { usUsagePage = HidNative.USAGE_PAGE_GENERIC, usUsage = HidNative.USAGE_GAMEPAD, dwFlags = HidNative.RIDEV_REMOVE },
        };
        if (!HidNative.RegisterRawInputDevices(remove, (uint)remove.Length, (uint)Marshal.SizeOf<HidNative.RAWINPUTDEVICE>()))
            InputLog.Info($"HID pads: could not drop the Raw Input registration ({Marshal.GetLastWin32Error()})");
        _registered = false;
    }

    // Direct reads remain alive across focus changes and do not reset Windows' idle timer.
    // Polling the device list also discovers hotplug while Raw Input is unregistered, and is the
    // only way a Steam Controller's puck is ever discovered (its page is never registered for).
    public void RefreshDirectDevices()
    {
        uint count = 0;
        uint size = (uint)Marshal.SizeOf<HidNative.RAWINPUTDEVICELIST>();
        if (HidNative.GetRawInputDeviceList(null, ref count, size) == unchecked((uint)-1)) return;
        var devices = new HidNative.RAWINPUTDEVICELIST[count];
        uint got = HidNative.GetRawInputDeviceList(devices, ref count, size);
        if (got == unchecked((uint)-1)) return;
        var present = devices.Take((int)got).Where(d => d.dwType == HidNative.RIM_TYPEHID).Select(d => d.hDevice).ToHashSet();
        // A direct reader whose device stopped answering (a sleep, a puck pulled and put back) has
        // ended; the pad is opened afresh even when Windows gave it the same handle.
        var ended = _quietReaders.Where(r => r.Pad.Direct && r.Ended).Select(r => r.Pad).ToHashSet();
        foreach (var handle in _pads.Where(p => !present.Contains(p.Key) || ended.Contains(p.Value)).Select(p => p.Key).ToArray())
            Remove(handle);
        foreach (var handle in present) TryAdd(handle);
    }

    /// <summary>A report read directly from a pad (quiet mode), on that pad's reader thread.</summary>
    private void OnDirectReport(HidPad pad, byte[] report, uint length, ushort[] usages)
    {
        if (pad.Direct && pad.ReadSteamStatus(report, length) is { } connected)
        {
            if (!connected) SetLive(pad, false);
            return;
        }
        if (!pad.Parse(report, length, usages, out var state, out var t)) return;
        if (!pad.Live) SetLive(pad, true);
        lock (_lock)
        {
            pad.State = state;
            if (pad.Shadowed) return;   // the cable's copy of this pad is the reading
            pad.TouchDx += t.Dx;
            pad.TouchDy += t.Dy;
            pad.TouchSpread += t.Spread;
            pad.TouchFingers = t.Fingers;
            pad.TouchClick = t.Click;
            Adopt(pad, state, t);
        }
    }

    /// <summary>
    /// A Steam Controller switched on or off. Its puck has four slots that are there whether or not
    /// a controller is in them, so a slot counts as a pad only from its first report until the puck
    /// says the controller has gone. What was held goes with it, or a pad switched off mid-press
    /// would hold the button for ever.
    /// </summary>
    private void SetLive(HidPad pad, bool live)
    {
        lock (_lock)
        {
            if (pad.Live == live) return;
            pad.Live = live;
            pad.State = default;
            pad.Anchored = false;
            pad.TouchDx = pad.TouchDy = pad.TouchFingers = 0;
            pad.TouchSpread = 0;
            pad.TouchClick = false;
            if (!live && _last == pad) _last = null;
        }
        InputLog.Info(live ? $"HID pad: {pad.Name} ({pad.Layout}, VID {pad.Vid:X4} PID {pad.Pid:X4}) connected" : $"HID pad: {pad.Name} disconnected");
        PadChanged?.Invoke(pad.Layout, pad.Name, live);
    }

    /// <summary>
    /// Whether this report makes the pad the reading. The reading is the pad that moved last,
    /// measured against its own anchor past the sticks' noise (as the launcher and the agent
    /// choose between XInput and HID), never merely the last to report: a DualSense reports every
    /// 4 ms whether or not it is touched, so "last to report" would hand the reading to a resting
    /// DualSense a few hundred times a second while an Xbox pad beside it was being pushed. Touch
    /// travel, a finger or a click counts as moving, so the touchpad is never stranded. Under the
    /// lock; the first report only seeds the anchor.
    /// </summary>
    private void Adopt(HidPad pad, in NativeMethods.XINPUT_GAMEPAD state, in TouchSample touch)
    {
        bool moved;
        if (!pad.Anchored) { pad.Anchor = state; pad.Anchored = true; moved = false; }
        else moved = StickPointer.Moved(state, pad.Anchor);
        if (moved) pad.Anchor = state;
        if (touch.Dx != 0 || touch.Dy != 0 || touch.Fingers > 0 || touch.Click) moved = true;
        if (_last is null || _last == pad || moved) { _last = pad; _seq++; }
    }

    /// <summary>
    /// One pad read through its own file handle while resting. ReadFile blocks until the pad
    /// sends a report (a DualSense does every 4 ms; a generic pad only on a change, which is a
    /// press, which is the point); Stop breaks the read with CancelSynchronousIo.
    /// </summary>
    private sealed class QuietReader
    {
        public HidPad Pad => _pad;
        private readonly HidGamepadReader _owner;
        private readonly HidPad _pad;
        private readonly Thread _thread;
        private volatile bool _stop;
        private volatile uint _tid;
        private volatile bool _ended;
        /// <summary>The read has finished, whether it was stopped or the device went away.</summary>
        public bool Ended => _ended;
        /// <summary>How often a held Steam Controller is told again; its own watchdog takes the
        /// setting back after about ten seconds (SDL and Steam both repeat it every three).</summary>
        private const int HoldEveryMs = 2500;

        public QuietReader(HidGamepadReader owner, HidPad pad)
        {
            _owner = owner;
            _pad = pad;
            _thread = new Thread(Run) { IsBackground = true, Name = "HidQuietReader" };
            _thread.Start();
        }

        public void Stop()
        {
            _stop = true;
            // Asked until it lands: a cancel sent between two reads cancels nothing, and an empty
            // slot of a Steam Controller's puck never sends the report that would end the next one.
            for (int i = 0; i < 30; i++)
            {
                uint tid = _tid;
                if (tid != 0)
                {
                    var h = HidNative.OpenThread(HidNative.THREAD_TERMINATE, false, tid);
                    if (h != IntPtr.Zero)
                    {
                        HidNative.CancelSynchronousIo(h);
                        NativeMethods.CloseHandle(h);
                    }
                }
                if (_thread.Join(50)) return;
            }
        }

        private void Run()
        {
            _tid = NativeMethods.GetCurrentThreadId();
            try
            {
                using var h = HidNative.CreateFile(_pad.Path, HidNative.GENERIC_READ, HidNative.FILE_SHARE_READ | HidNative.FILE_SHARE_WRITE,
                    IntPtr.Zero, HidNative.OPEN_EXISTING, 0, IntPtr.Zero);
                // Writing needs a handle of its own, so a refusal costs the hold and not the pad.
                using var hold = _pad.Direct ? HidNative.CreateFile(_pad.Path, HidNative.GENERIC_READ | HidNative.GENERIC_WRITE,
                    HidNative.FILE_SHARE_READ | HidNative.FILE_SHARE_WRITE, IntPtr.Zero, HidNative.OPEN_EXISTING, 0, IntPtr.Zero) : null;
                long nextHold = 0;
                bool holdFailed = false;
                if (h.IsInvalid)
                {
                    int error = Marshal.GetLastWin32Error();
                    bool first;
                    lock (_owner._refused) first = _owner._refused.Add(_pad.Path);
                    if (first) InputLog.Info($"HID pad: {_pad.Name}: cannot open for a direct read (error {error}); "
                        + (_pad.Direct ? "another program may be holding it" : "it will not wake the launcher"));
                    return;
                }
                lock (_owner._refused) _owner._refused.Remove(_pad.Path);
                int len = Math.Max(_pad.InputReportLength, 64);
                var buf = new byte[len];
                var usages = new ushort[Math.Max(1, _pad.MaxUsages)];
                while (!_stop)
                {
                    if (!HidNative.ReadFile(h, buf, (uint)len, out uint got, IntPtr.Zero))
                    {
                        int err = Marshal.GetLastWin32Error();
                        if (!_stop) InputLog.Info($"HID pad: {_pad.Name}: direct read ended (error {err})");
                        return;
                    }
                    if (got > 0 && !_stop) _owner.OnDirectReport(_pad, buf, got, usages);
                    if (hold is null || !_pad.Live) continue;
                    // 0.7 ms on this thread, between two reports 3.8 ms apart (Dec 23 2026).
                    if (!_owner._holdSteamPads) nextHold = 0;
                    else if (Environment.TickCount64 >= nextHold)
                    {
                        nextHold = Environment.TickCount64 + HoldEveryMs;
                        if (!HidPad.SendHold(hold) && !holdFailed)
                        {
                            holdFailed = true;
                            InputLog.Info($"HID pad: {_pad.Name}: cannot switch off its own mouse and keyboard (error {Marshal.GetLastWin32Error()})");
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                if (!_stop) InputLog.Info($"HID pad: {_pad.Name}: direct read failed: {ex.Message}");
            }
            finally
            {
                _ended = true;
                if (!_stop && _pad.Direct) _owner.SetLive(_pad, false);
            }
        }
    }

    /// <summary>WM_INPUT: one or more reports from a device. Parsed here, on the window thread.</summary>
    public void OnInput(IntPtr hRawInput)
    {
        uint size = 0;
        if (HidNative.GetRawInputData(hRawInput, HidNative.RID_INPUT, null, ref size, HidNative.RawInputHeaderSize) != 0 || size == 0) return;
        if (_buffer.Length < size) _buffer = new byte[size];
        if (HidNative.GetRawInputData(hRawInput, HidNative.RID_INPUT, _buffer, ref size, HidNative.RawInputHeaderSize) == unchecked((uint)-1)) return;
        OnInputData(_buffer, size);
    }

    /// <summary>The body of a WM_INPUT already read into a buffer (the window reads it once and
    /// hands HID reports here, keyboard and mouse elsewhere).</summary>
    public void OnInputData(byte[] buffer, uint size)
    {
        if (!_registered) return;
        _buffer = buffer;
        if (BitConverter.ToUInt32(_buffer, 0) != HidNative.RIM_TYPEHID) return;
        var hDevice = (IntPtr)BitConverter.ToInt64(_buffer, 8);
        int header = (int)HidNative.RawInputHeaderSize;
        uint sizeHid = BitConverter.ToUInt32(_buffer, header);
        uint count = BitConverter.ToUInt32(_buffer, header + 4);
        int data = header + 8;
        if (sizeHid == 0 || count == 0 || data + sizeHid * count > size) return;

        HidPad? pad;
        lock (_lock) _pads.TryGetValue(hDevice, out pad);
        if (pad?.Direct == true) return;   // has a reader of its own
        // A pad that arrived without a WM_INPUT_DEVICE_CHANGE (they are not guaranteed) is
        // still worth reading; add it on its first report.
        pad ??= TryAdd(hDevice);
        if (pad is null) return;
        // In quiet mode the direct readers own every pad but the Xbox ones: their Raw Input copy
        // here would be the same report twice, touch travel included.
        if (_quiet && !ThroughRawInput(pad)) return;

        if (_report.Length < sizeHid) _report = new byte[sizeHid];
        if (_usages.Length < pad.MaxUsages) _usages = new ushort[pad.MaxUsages];
        bool any = false;
        var state = default(NativeMethods.XINPUT_GAMEPAD);
        var touch = default(TouchSample);
        for (uint i = 0; i < count; i++)
        {
            Buffer.BlockCopy(_buffer, data + (int)(i * sizeHid), _report, 0, (int)sizeHid);
            bool parsedOk = pad.Parse(_report, sizeHid, _usages, out var parsed, out var t);
            ReportTrace?.Invoke(pad, _report, sizeHid, parsedOk, parsed);
            if (!parsedOk) continue;
            any = true;
            state = parsed;
            // Travel adds up across the reports in one message; fingers and the click are the latest word.
            touch = new TouchSample(touch.Dx + t.Dx, touch.Dy + t.Dy, touch.Spread + t.Spread, t.Fingers, t.Click);
        }
        if (!any) return;

        lock (_lock)
        {
            pad.State = state;
            if (pad.Shadowed) return;   // the cable's copy of this pad is the reading
            pad.TouchDx += touch.Dx;
            pad.TouchDy += touch.Dy;
            pad.TouchSpread += touch.Spread;
            pad.TouchFingers = touch.Fingers;
            pad.TouchClick = touch.Click;
            Adopt(pad, state, touch);
        }
    }

    /// <summary>
    /// One reading per physical pad. A DualSense plugged in while it is paired stays on Bluetooth
    /// as well, and Windows lists it twice; read as two pads, "the last to report" flipped between
    /// them a few hundred times a second (653 in 3 s, measured Oct 8 2026), and since the radio's
    /// copy of the stick lags the cable's, every push read as a sawtooth -- the jittery pointer on
    /// every desktop. The cable wins: the Bluetooth instance is shadowed while a wired instance of
    /// the same pad (SamePhysicalPad) is present, and takes over the moment the cable goes. Its
    /// touch travel is dropped on either change, or it would land as one jump. Under the lock.
    /// </summary>
    private void Reconcile()
    {
        foreach (var pad in _pads.Values)
        {
            bool shadowed = pad.Bluetooth && _pads.Values.Any(other => other != pad && !other.Bluetooth
                && HidPad.SamePhysicalPad(pad.Vid, pad.Pid, pad.Serial, other.Vid, other.Pid, other.Serial));
            if (shadowed == pad.Shadowed) continue;
            pad.Shadowed = shadowed;
            pad.TouchDx = 0; pad.TouchDy = 0; pad.TouchSpread = 0;
            InputLog.Info(shadowed ? $"HID pad: {pad.Name} is on the cable as well; reading the cable"
                                   : $"HID pad: {pad.Name}: the cable has gone; reading Bluetooth");
        }
        if (_last?.Shadowed == true) _last = null;
    }

    /// <summary>Every pad instance the reader holds, for diagnostics.</summary>
    public IReadOnlyList<(string Name, string Path, string Serial, bool Bluetooth, bool Shadowed)> Describe()
    {
        lock (_lock) return _pads.Values.Select(p => (p.Name, p.Path, p.Serial, p.Bluetooth, p.Shadowed)).ToList();
    }

    /// <summary>What the gamepad thread reads every tick. Reading drains the touchpad travel --
    /// unless the caller only wants the sticks and buttons (the input agent's own pointer tick,
    /// between two replies to the launcher, which is where the touch travel is going).</summary>
    public HidPadSnapshot Snapshot(bool drainTouch = true)
    {
        lock (_lock)
        {
            var p = _last ?? _pads.Values.FirstOrDefault(x => x.Live && !x.Shadowed) ?? _pads.Values.FirstOrDefault(x => x.Live);
            if (p is null) return default;
            var snap = new HidPadSnapshot(true, p.Layout, p.Name, p.InstanceId, p.State, _seq,
                p.TouchDx, p.TouchDy, p.TouchSpread, p.TouchFingers, p.TouchClick, p.Battery, p.Charging);
            if (drainTouch)
            {
                p.TouchDx = 0;
                p.TouchDy = 0;
                p.TouchSpread = 0;
            }
            return snap;
        }
    }

    private HidPad? TryAdd(IntPtr hDevice)
    {
        lock (_lock) if (_pads.ContainsKey(hDevice)) return _pads[hDevice];

        HidPad? pad;
        try { pad = HidPad.Open(hDevice, IncludeXbox, _steamOnly); }
        catch (Exception ex) { InputLog.Info($"HID pad: could not open device: {ex.Message}"); return null; }
        if (pad is null) return null;

        lock (_lock) { _pads[hDevice] = pad; Reconcile(); }
        if (pad.Direct || (_quiet && !ThroughRawInput(pad))) _quietReaders.Add(new QuietReader(this, pad));
        if (pad.Direct) return pad;   // announced when a controller turns out to be there (SetLive)
        InputLog.Info($"HID pad: {pad.Name} ({pad.Layout}, VID {pad.Vid:X4} PID {pad.Pid:X4}, {pad.ButtonCount} buttons)");
        PadChanged?.Invoke(pad.Layout, pad.Name, true);
        return pad;
    }
}

/// <summary>Where a HID button lands in XInput's button word.</summary>
/// <para>Share is the pad's own screenshot button where it has one of its own (Capture on a Switch
/// Pro); a DualSense's Create is Back, since it is also the pad's View button, and the pad loop
/// tells the two apart by the pad's family.</para>
internal enum PadButton { None, A, B, X, Y, LB, RB, LT, RT, Back, Start, LS, RS, Guide, Share }

/// <summary>One HID gamepad: its parsed descriptor, its button map, and its last state.</summary>
internal sealed class HidPad : IDisposable
{
    public string Name { get; private set; } = "";
    public string Layout { get; private set; } = "generic";
    public string InstanceId { get; private set; } = "";
    /// <summary>The device-interface path, for opening the pad directly while resting.</summary>
    public string Path { get; private set; } = "";
    /// <summary>The serial the device reports, if any. A DualSense gives its Bluetooth address on
    /// the cable too, which is how the same pad on both transports is told from two pads.</summary>
    public string Serial { get; private set; } = "";
    public bool Bluetooth { get; private set; }
    /// <summary>True while another instance of this same physical pad is the one being read (it
    /// is on the cable, this one is on Bluetooth): its reports keep its state current and nothing
    /// else -- they never become the reading and never add touch travel.</summary>
    public bool Shadowed { get; set; }
    /// <summary>A Steam Controller: read through a file handle whatever the reader's mode, since
    /// Raw Input is never asked for it.</summary>
    public bool Direct { get; private set; }
    /// <summary>There is a controller here. Always, but for a slot of a Steam Controller's puck.</summary>
    public bool Live { get; set; } = true;
    /// <summary>Charge in percent and whether it is on the cable, from a Steam Controller's own
    /// report; null until it has sent one, and for every other pad.</summary>
    public int? Battery { get; private set; }
    public bool Charging { get; private set; }

    /// <summary>Are two instances one physical pad? Same vendor and product, and not two different
    /// serials: a serial is compared by its hex digits, so "0C:27:56:5B:1C:5B" is "0c27565b1c5b",
    /// and a missing serial on either side cannot say they differ.</summary>
    internal static bool SamePhysicalPad(uint vidA, uint pidA, string serialA, uint vidB, uint pidB, string serialB)
    {
        if (vidA != vidB || pidA != pidB) return false;
        string a = SerialKey(serialA), b = SerialKey(serialB);
        return a.Length < 8 || b.Length < 8 || a == b;
    }
    internal static string SerialKey(string serial) => new(serial.Where(Uri.IsHexDigit).Select(char.ToLowerInvariant).ToArray());
    /// <summary>The longest input report the pad sends, report id included, from its caps.</summary>
    public int InputReportLength { get; private set; }
    public uint Vid { get; private set; }
    public uint Pid { get; private set; }
    public int ButtonCount { get; private set; }
    /// <summary>The longest usage list a report can carry, so the reader's buffer is never too small.</summary>
    public int MaxUsages { get; private set; }
    public NativeMethods.XINPUT_GAMEPAD State;
    /// <summary>Where the pad last registered as moving, for the reader's choice of which pad is
    /// the reading (HidGamepadReader.Adopt); the first report seeds it.</summary>
    public NativeMethods.XINPUT_GAMEPAD Anchor;
    public bool Anchored;
    /// <summary>Touchpad travel accumulated since the reader last drained it, plus the latest finger count and click.</summary>
    public int TouchDx, TouchDy, TouchFingers;
    public double TouchSpread;
    public bool TouchClick;

    private IntPtr _preparsed;
    private PadButton[] _map = Array.Empty<PadButton>();
    private readonly Dictionary<ushort, Axis> _axes = new();
    private uint _maxButtons, _maxGeneric;
    private byte _reportId;
    private bool _rightStickOnZ, _triggersOnRxRy, _triggersOnZ;
    private SonyLayout? _sony;
    private struct Contact { public int Id, X, Y; }
    private readonly Contact[] _contacts = { new() { Id = -1 }, new() { Id = -1 } };
    private double _lastSpread = -1;
    private bool _nativeLogged;

    private readonly record struct Axis(ushort LinkCollection, int Min, int Max, ushort BitSize, bool HasNull, byte ReportId);

    /// <summary>What the descriptor declared and how the parse reads it, for the probes.</summary>
    public string DescribeCaps() => $"layout {Layout}, report id {_reportId}, input report {InputReportLength} bytes, {_maxButtons} buttons, "
        + $"{_maxGeneric} generic usages; axes " + string.Join(", ", _axes.Select(kv =>
            $"0x{kv.Key:X2}[coll {kv.Value.LinkCollection} {kv.Value.Min}..{kv.Value.Max} {kv.Value.BitSize} bits{(kv.Value.HasNull ? " null" : "")} rid {kv.Value.ReportId}]"))
        + $"; rightStickOnZ {_rightStickOnZ}, triggersOnRxRy {_triggersOnRxRy}, triggersOnZ {_triggersOnZ}";

    /* ---- Sony's full reports, read by hand ----

       The descriptor-described part of a DualSense report stops at the buttons; the touchpad,
       like the gyro, lives in the vendor bytes after it, which hid.dll cannot name. The layout is
       the same one the Linux hid-playstation driver reads. Over USB the pad sends it by default
       (report 0x01, 64 bytes). Over Bluetooth it sends a 10-byte 0x01 with no touch data until
       something reads its calibration feature report, after which it switches to the full 0x31 --
       the same body at a different offset, with a CRC on the end. Steam does exactly that read,
       and it used to leave the pad unreadable here; now it is what we ask for ourselves.

       Offsets are from the start of the body. The DualShock 4 is laid out differently and is
       unverified on hardware. */
    private readonly record struct SonyLayout(int Axes, int Triggers, int Buttons, int Touch,
        byte UsbReport, int UsbLength, byte BtReport, int BtBody, int BtLength, byte FeatureReport, int FeatureLength);

    private static readonly SonyLayout DualSenseLayout = new(Axes: 0, Triggers: 4, Buttons: 7, Touch: 32,
        UsbReport: 0x01, UsbLength: 64, BtReport: 0x31, BtBody: 2, BtLength: 78, FeatureReport: 0x05, FeatureLength: 41);
    private static readonly SonyLayout DualShock4Layout = new(Axes: 0, Triggers: 7, Buttons: 4, Touch: 34,
        UsbReport: 0x01, UsbLength: 64, BtReport: 0x11, BtBody: 3, BtLength: 78, FeatureReport: 0x02, FeatureLength: 37);

    private static SonyLayout? SonyLayoutFor(uint vid, uint pid)
    {
        if (vid != 0x054C) return null;
        return pid switch
        {
            0x0CE6 or 0x0DF2 => DualSenseLayout,            // DualSense, DualSense Edge
            0x05C4 or 0x09CC or 0x0BA0 => DualShock4Layout,  // DualShock 4 v1, v2, USB wireless adapter
            _ => null,
        };
    }

    /// <summary>A HID-over-Bluetooth device path carries the HID profile's service UUID.</summary>
    private static bool IsBluetooth(string path) =>
        path.Contains("00001124-0000-1000-8000-00805f9b34fb", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Ask a Sony pad on Bluetooth for its full reports, by reading the calibration feature
    /// report -- the read itself is the switch. Needs a read/write handle, which is refused
    /// while another program holds the pad exclusively; that is only logged.
    /// </summary>
    private static void EnableFullReports(string path, in SonyLayout l, string name)
    {
        try
        {
            using var h = HidNative.CreateFile(path, HidNative.GENERIC_READ | HidNative.GENERIC_WRITE,
                HidNative.FILE_SHARE_READ | HidNative.FILE_SHARE_WRITE, IntPtr.Zero, HidNative.OPEN_EXISTING, 0, IntPtr.Zero);
            if (h.IsInvalid)
            {
                InputLog.Info($"HID pad: {name}: cannot open for the full-report switch (error {Marshal.GetLastWin32Error()}); no touchpad over Bluetooth");
                return;
            }
            var buf = new byte[l.FeatureLength];
            buf[0] = l.FeatureReport;
            bool ok = HidNative.HidD_GetFeature(h, buf, (uint)buf.Length);
            InputLog.Info(ok ? $"HID pad: {name}: full Bluetooth reports requested"
                        : $"HID pad: {name}: full-report switch refused (error {Marshal.GetLastWin32Error()})");
        }
        catch (Exception ex) { InputLog.Info($"HID pad: {name}: full-report switch failed: {ex.Message}"); }
    }

    /// <summary>
    /// One of Sony's full reports to a state, touchpad included. False for anything else -- the
    /// short Bluetooth report among them, which the descriptor path still handles.
    /// </summary>
    private bool ParseSony(in SonyLayout l, byte[] r, uint length, out NativeMethods.XINPUT_GAMEPAD pad, out TouchSample touch)
    {
        pad = default;
        touch = default;
        int o;
        if (r[0] == l.UsbReport && length >= l.UsbLength) o = 1;
        else if (r[0] == l.BtReport && length >= l.BtLength) o = l.BtBody;
        else return false;

        byte b0 = r[o + l.Buttons], b1 = r[o + l.Buttons + 1], b2 = r[o + l.Buttons + 2];
        ushort buttons = 0;
        // The hat is the low nibble of the first button byte: 0 is up, clockwise to 7, 8 is released.
        int hat = b0 & 0x0F;
        if (hat <= 7)
        {
            if (hat is 7 or 0 or 1) buttons |= NativeMethods.XINPUT_GAMEPAD_DPAD_UP;
            if (hat is 1 or 2 or 3) buttons |= NativeMethods.XINPUT_GAMEPAD_DPAD_RIGHT;
            if (hat is 3 or 4 or 5) buttons |= NativeMethods.XINPUT_GAMEPAD_DPAD_DOWN;
            if (hat is 5 or 6 or 7) buttons |= NativeMethods.XINPUT_GAMEPAD_DPAD_LEFT;
        }
        if ((b0 & 0x10) != 0) buttons |= NativeMethods.XINPUT_GAMEPAD_X;              // Square
        if ((b0 & 0x20) != 0) buttons |= NativeMethods.XINPUT_GAMEPAD_A;              // Cross
        if ((b0 & 0x40) != 0) buttons |= NativeMethods.XINPUT_GAMEPAD_B;              // Circle
        if ((b0 & 0x80) != 0) buttons |= NativeMethods.XINPUT_GAMEPAD_Y;              // Triangle
        if ((b1 & 0x01) != 0) buttons |= NativeMethods.XINPUT_GAMEPAD_LEFT_SHOULDER;  // L1
        if ((b1 & 0x02) != 0) buttons |= NativeMethods.XINPUT_GAMEPAD_RIGHT_SHOULDER; // R1
        if ((b1 & 0x10) != 0) buttons |= NativeMethods.XINPUT_GAMEPAD_BACK;           // Create / Share
        if ((b1 & 0x20) != 0) buttons |= NativeMethods.XINPUT_GAMEPAD_START;          // Options
        if ((b1 & 0x40) != 0) buttons |= NativeMethods.XINPUT_GAMEPAD_LEFT_THUMB;     // L3
        if ((b1 & 0x80) != 0) buttons |= NativeMethods.XINPUT_GAMEPAD_RIGHT_THUMB;    // R3
        if ((b2 & 0x01) != 0) buttons |= NativeMethods.XINPUT_GAMEPAD_GUIDE;          // PS
        pad.wButtons = buttons;

        pad.sThumbLX = Axis8(r[o + l.Axes], false);
        pad.sThumbLY = Axis8(r[o + l.Axes + 1], true);
        pad.sThumbRX = Axis8(r[o + l.Axes + 2], false);
        pad.sThumbRY = Axis8(r[o + l.Axes + 3], true);
        pad.bLeftTrigger = Math.Max(r[o + l.Triggers], (b1 & 0x04) != 0 ? (byte)255 : (byte)0);
        pad.bRightTrigger = Math.Max(r[o + l.Triggers + 1], (b1 & 0x08) != 0 ? (byte)255 : (byte)0);

        // Two touch points, four bytes each: a contact byte whose top bit is set while NOTHING is
        // touching and whose low bits number the touch, then x (12 bits) and y (12 bits) packed.
        // Travel is only counted while the same numbered touch continues, so a finger lifting
        // and landing elsewhere never throws the pointer across the screen.
        //
        // Both points are tracked. The travel reported is the AVERAGE of the contacts that carried
        // on from the last report -- the centroid's motion -- which is what a two-finger scroll
        // follows and, with one finger, is simply that finger. The spread is how much further
        // apart the two got, for a pinch, and only counts while both carried on.
        int p = o + l.Touch;
        int fingers = 0, moved = 0, sumDx = 0, sumDy = 0;
        bool bothContinued = true;
        for (int slot = 0; slot < 2; slot++)
        {
            int q = p + slot * 4;
            ref var c = ref _contacts[slot];
            if ((r[q] & 0x80) != 0) { c.Id = -1; bothContinued = false; continue; }
            fingers++;
            int id = r[q] & 0x7F;
            int x = ((r[q + 2] & 0x0F) << 8) | r[q + 1];
            int y = (r[q + 3] << 4) | (r[q + 2] >> 4);
            if (c.Id == id) { sumDx += x - c.X; sumDy += y - c.Y; moved++; }
            else bothContinued = false;
            c.Id = id; c.X = x; c.Y = y;
        }
        int dx = moved > 0 ? sumDx / moved : 0, dy = moved > 0 ? sumDy / moved : 0;

        double spread = 0;
        double dist = fingers == 2
            ? Math.Sqrt(Math.Pow(_contacts[0].X - _contacts[1].X, 2) + Math.Pow(_contacts[0].Y - _contacts[1].Y, 2))
            : -1;
        if (bothContinued && fingers == 2 && _lastSpread >= 0) spread = dist - _lastSpread;
        _lastSpread = dist;

        touch = new TouchSample(dx, dy, spread, fingers, (b2 & 0x02) != 0);

        if (!_nativeLogged)
        {
            _nativeLogged = true;
            InputLog.Info($"HID pad: {Name}: reading full reports (id 0x{r[0]:X2}, {length} bytes; touch bytes {Convert.ToHexString(r, p, 8)})");
        }
        return true;
    }

    /* ---- the Steam Controller (2026) ----

       Vendor reports, in the layout SDL's driver for it reads (SDL_hidapi_steam_triton.c, zlib
       licence; Valve calls the pad "Triton"). Checked on the user's own through the puck, Dec 23
       2026: 54-byte 0x42 reports, 265 a second, still or not.

         0x42 (0x45 over Bluetooth)   the state: a counter, 32 button bits, two triggers (0..32767),
                                      two sticks (up positive), the left and the right touchpad
                                      (x, y up positive, pressure), then motion, which is not read
         0x47                         the same with two more bytes in front of the touchpads
         0x43                         the battery: how it is charging, then percent
         0x79, 0x46                   the puck: 1 the controller has gone, 2 it is there

       The first Steam Controller (2015, 28DE:1102 and 1142) speaks another protocol and is not read. */
    private const uint ValveVid = 0x28DE;
    private const ushort SteamPadUsage = 1;
    internal static bool IsSteamPad(uint vid, uint pid) => vid == ValveVid
        && pid is 0x1302 or 0x1303 or 0x1304 or 0x1305;   // the cable, Bluetooth, and the two pucks

    /// <summary>
    /// The touchpads in a DualSense's units, which is what the gestures are tuned in: 37 to a
    /// millimetre, so a pad 34.5 mm across is about 1280 rather than 65536.
    /// </summary>
    private const double SteamPadUnits = 1280.0 / 65536;

    /// <summary>
    /// Anything a Steam Controller sends that is not its state. True or false for the puck saying a
    /// controller is there or gone, true for a battery report, null for a report that is not one.
    /// </summary>
    internal bool? ReadSteamStatus(byte[] r, uint length)
    {
        switch (r[0])
        {
            case 0x43 when length >= 3:
                Charging = r[1] is 2 or 4;   // charging, or full and still on the cable
                Battery = Math.Min(r[2], (byte)100);
                return true;
            case 0x79 or 0x46 when length >= 2:
                return r[1] != 1;
            default:
                return null;
        }
    }

    /// <summary>Which touchpad the touch in progress belongs to: 0 none, 1 the right, 2 the left.</summary>
    private int _steamTouch;

    /// <summary>
    /// A Steam Controller's state. The right touchpad is one finger on a laptop's and the left one
    /// is two, which gives the pair what the gestures already do with one pad: the right moves the
    /// pointer, its press is a click; the left scrolls and coasts, its press is a right click.
    ///
    /// One of them at a time. The left landing takes over from the right, as a second finger does;
    /// the right landing during a left touch waits for it to lift, and then to be put down again,
    /// or a scroll would end in a jump of the pointer.
    /// </summary>
    internal bool ParseSteam(byte[] r, uint length, out NativeMethods.XINPUT_GAMEPAD pad, out TouchSample touch)
    {
        pad = default;
        touch = default;
        int pads = r[0] switch { 0x42 or 0x45 => 18, 0x47 => 20, _ => 0 };
        if (pads == 0 || length < pads + 12) return false;

        uint b = BitConverter.ToUInt32(r, 2);
        ushort buttons = 0;
        if ((b & 0x00000001) != 0) buttons |= NativeMethods.XINPUT_GAMEPAD_A;
        if ((b & 0x00000002) != 0) buttons |= NativeMethods.XINPUT_GAMEPAD_B;
        if ((b & 0x00000004) != 0) buttons |= NativeMethods.XINPUT_GAMEPAD_X;
        if ((b & 0x00000008) != 0) buttons |= NativeMethods.XINPUT_GAMEPAD_Y;
        if ((b & 0x00000020) != 0) buttons |= NativeMethods.XINPUT_GAMEPAD_RIGHT_THUMB;
        if ((b & 0x00000040) != 0) buttons |= NativeMethods.XINPUT_GAMEPAD_START;   // the right of the two small buttons
        if ((b & 0x00000200) != 0) buttons |= NativeMethods.XINPUT_GAMEPAD_RIGHT_SHOULDER;
        if ((b & 0x00000400) != 0) buttons |= NativeMethods.XINPUT_GAMEPAD_DPAD_DOWN;
        if ((b & 0x00000800) != 0) buttons |= NativeMethods.XINPUT_GAMEPAD_DPAD_RIGHT;
        if ((b & 0x00001000) != 0) buttons |= NativeMethods.XINPUT_GAMEPAD_DPAD_LEFT;
        if ((b & 0x00002000) != 0) buttons |= NativeMethods.XINPUT_GAMEPAD_DPAD_UP;
        if ((b & 0x00004000) != 0) buttons |= NativeMethods.XINPUT_GAMEPAD_BACK;    // the left one
        if ((b & 0x00008000) != 0) buttons |= NativeMethods.XINPUT_GAMEPAD_LEFT_THUMB;
        if ((b & 0x00010000) != 0) buttons |= NativeMethods.XINPUT_GAMEPAD_GUIDE;   // Steam
        if ((b & 0x00080000) != 0) buttons |= NativeMethods.XINPUT_GAMEPAD_LEFT_SHOULDER;
        // The four grip buttons (0x80, 0x100, 0x20000, 0x40000) and "..." (0x10) have nothing in
        // XInput's shape to be, and are not read.
        pad.wButtons = buttons;
        pad.bLeftTrigger = (b & 0x08000000) != 0 ? (byte)255 : SteamTrigger(BitConverter.ToInt16(r, 6));
        pad.bRightTrigger = (b & 0x00800000) != 0 ? (byte)255 : SteamTrigger(BitConverter.ToInt16(r, 8));
        pad.sThumbLX = BitConverter.ToInt16(r, 10);
        pad.sThumbLY = BitConverter.ToInt16(r, 12);
        pad.sThumbRX = BitConverter.ToInt16(r, 14);
        pad.sThumbRY = BitConverter.ToInt16(r, 16);

        ref var left = ref _contacts[0];
        ref var right = ref _contacts[1];
        bool leftDown = (b & 0x02000000) != 0, rightDown = (b & 0x00200000) != 0;
        bool leftLanded = leftDown && left.Id < 0, rightLanded = rightDown && right.Id < 0;
        if ((_steamTouch == 1 && !rightDown) || (_steamTouch == 2 && !leftDown)) _steamTouch = 0;
        if (leftLanded) _steamTouch = 2;
        else if (rightLanded && _steamTouch == 0) _steamTouch = 1;
        var (lx, ly) = SteamTravel(ref left, leftDown, r, pads);
        var (rx, ry) = SteamTravel(ref right, rightDown, r, pads + 6);
        touch = _steamTouch switch
        {
            1 => new TouchSample(rx, ry, 0, 1, (b & 0x00400000) != 0),
            2 => new TouchSample(lx, ly, 0, 2, (b & 0x04000000) != 0),
            _ => default,
        };
        return true;
    }

    private static byte SteamTrigger(short v) => (byte)(Math.Max(v, (short)0) >> 7);

    /// <summary>A finger's travel on one touchpad since the last report, down positive like a
    /// DualSense's; none for the report it lands on.</summary>
    private static (int Dx, int Dy) SteamTravel(ref Contact c, bool down, byte[] r, int at)
    {
        if (!down) { c.Id = -1; return default; }
        int x = (int)Math.Round(BitConverter.ToInt16(r, at) * SteamPadUnits);
        int y = -(int)Math.Round(BitConverter.ToInt16(r, at + 2) * SteamPadUnits);
        var travel = c.Id < 0 ? default : (x - c.X, y - c.Y);
        c.Id = 0; c.X = x; c.Y = y;
        return travel;
    }

    /// <summary>
    /// Tell a Steam Controller to stop being a mouse and a keyboard: feature report 1, "set
    /// settings" (0x87), one setting of three bytes, number 9 (lizard mode) to 0 (off).
    /// </summary>
    internal static bool SendHold(Microsoft.Win32.SafeHandles.SafeFileHandle h)
    {
        if (h.IsInvalid) return false;
        var m = new byte[64];
        m[0] = 1; m[1] = 0x87; m[2] = 3; m[3] = 9;
        return HidNative.HidD_SetFeature(h, m, (uint)m.Length);
    }

    /// <summary>A Steam Controller with no device behind it, for the tests.</summary>
    internal static HidPad SteamForTest() => new() { Direct = true, Live = false, Layout = "steam", Name = "Steam Controller" };

    private static short Axis8(byte v, bool invert)
    {
        double t = (v - 127.5) / 127.5;
        if (invert) t = -t;
        return (short)Math.Round(Math.Clamp(t, -1, 1) * 32767);
    }

    // Generic Desktop usages
    private const ushort X = 0x30, Y = 0x31, Z = 0x32, Rx = 0x33, Ry = 0x34, Rz = 0x35, Hat = 0x39;
    private const ushort DpadUp = 0x90, DpadDown = 0x91, DpadRight = 0x92, DpadLeft = 0x93;

    /* ---- button maps, by HID button number (1-based) ----

       Sony's order, which is also what most generic pads follow because most of them are shaped
       like a DualShock: Square, Cross, Circle, Triangle, L1, R1, L2, R2, Share/Create, Options,
       L3, R3, PS, then the touchpad and the mute button, which have no XInput equivalent. It is
       the order the DualShock 4 and the DualSense declare in their own report descriptors. */
    private static readonly PadButton[] SonyMap =
    {
        PadButton.X, PadButton.A, PadButton.B, PadButton.Y, PadButton.LB, PadButton.RB, PadButton.LT, PadButton.RT,
        PadButton.Back, PadButton.Start, PadButton.LS, PadButton.RS, PadButton.Guide, PadButton.None, PadButton.None,
    };

    /* The Switch Pro controller in the "simple HID" mode it uses over Bluetooth: B, A, Y, X, L, R,
       ZL, ZR, Minus, Plus, L stick, R stick, Home, Capture. Mapped by POSITION, the way Steam and
       Windows both do it: Nintendo's B is the bottom button, so it is "A" to the launcher, and the
       legend draws the B glyph next to "Select" so what is shown is what is pressed. (Over USB the
       Pro controller sends nothing until it has been through a handshake; Bluetooth is the way.) */
    private static readonly PadButton[] SwitchMap =
    {
        PadButton.A, PadButton.B, PadButton.X, PadButton.Y, PadButton.LB, PadButton.RB, PadButton.LT, PadButton.RT,
        PadButton.Back, PadButton.Start, PadButton.LS, PadButton.RS, PadButton.Guide, PadButton.Share,
    };

    /* An Xbox pad's own HID interface, the "IG_" device XInput also reads: A, B, X, Y, LB, RB,
       View, Menu, left stick, right stick, in that order, the D-pad as a hat switch, and both
       triggers sharing Z around its centre. No Guide button. Read only where XInput goes blank:
       behind a locked session (the sign-in screen) XInput keeps the slot connected and the packet
       counter moving but reports every axis at rest (--xinput-lock-probe, Oct 9 2026). */
    private static readonly PadButton[] XboxMap =
    {
        PadButton.A, PadButton.B, PadButton.X, PadButton.Y, PadButton.LB, PadButton.RB,
        PadButton.Back, PadButton.Start, PadButton.LS, PadButton.RS,
    };

    private static (string layout, PadButton[] map) LayoutFor(uint vid, uint pid, bool xinput)
    {
        if (xinput) return ("xbox", XboxMap);                 // any XInput-compatible pad, by its IG_ path
        if (vid == 0x054C) return ("playstation", SonyMap);   // Sony: DualShock 4, DualSense, DualSense Edge
        if (vid == 0x057E) return ("switch", SwitchMap);      // Nintendo: Pro Controller, and 8BitDo pads in Switch mode
        return ("generic", SonyMap);
    }

    public static HidPad? Open(IntPtr hDevice, bool includeXbox = false, bool steamOnly = false)
    {
        // What kind of device, and is it one of ours?
        var info = new HidNative.RID_DEVICE_INFO { cbSize = 32 };
        uint infoSize = 32;
        var pInfo = Marshal.AllocHGlobal(32);
        try
        {
            Marshal.StructureToPtr(info, pInfo, false);
            if (HidNative.GetRawInputDeviceInfo(hDevice, HidNative.RIDI_DEVICEINFO, pInfo, ref infoSize) == unchecked((uint)-1)) return null;
            info = Marshal.PtrToStructure<HidNative.RID_DEVICE_INFO>(pInfo);
        }
        finally { Marshal.FreeHGlobal(pInfo); }
        if (info.dwType != HidNative.RIM_TYPEHID) return null;
        bool steam = IsSteamPad(info.dwVendorId, info.dwProductId)
            && info.usUsagePage == HidNative.USAGE_PAGE_VENDOR && info.usUsage == SteamPadUsage;
        if (steamOnly && !steam) return null;
        if (!steam && (info.usUsagePage != HidNative.USAGE_PAGE_GENERIC
            || (info.usUsage != HidNative.USAGE_JOYSTICK && info.usUsage != HidNative.USAGE_GAMEPAD))) return null;

        var path = DeviceName(hDevice);
        if (path is null) return null;
        // XInput's own devices. XInput has the Guide button and the battery for them, and reading
        // the same pad twice would double every press -- unless the caller asks, which the agent's
        // Winlogon worker does, since XInput reports nothing behind a locked session.
        bool xinput = path.Contains("IG_", StringComparison.OrdinalIgnoreCase);
        if (xinput && !includeXbox) return null;

        // The descriptor, parsed by hid.dll.
        uint ppSize = 0;
        if (HidNative.GetRawInputDeviceInfo(hDevice, HidNative.RIDI_PREPARSEDDATA, IntPtr.Zero, ref ppSize) != 0 || ppSize == 0) return null;
        var preparsed = Marshal.AllocHGlobal((int)ppSize);
        if (HidNative.GetRawInputDeviceInfo(hDevice, HidNative.RIDI_PREPARSEDDATA, preparsed, ref ppSize) == unchecked((uint)-1))
        {
            Marshal.FreeHGlobal(preparsed);
            return null;
        }

        var pad = new HidPad { _preparsed = preparsed, Vid = info.dwVendorId, Pid = info.dwProductId, InstanceId = InstanceIdOf(path), Path = path,
            Bluetooth = IsBluetooth(path), Serial = SerialString(path) ?? "" };
        if (steam)
        {
            // Nothing in the descriptor to parse beyond the report's length. The puck's slots all
            // carry the puck's name, so the pad is given its own.
            pad.Direct = true;
            pad.Live = false;
            pad.Layout = "steam";
            pad.Name = "Steam Controller";
            if (HidNative.HidP_GetCaps(preparsed, out var caps) == HidNative.HIDP_STATUS_SUCCESS) pad.InputReportLength = caps.InputReportByteLength;
            return pad;
        }
        (pad.Layout, pad._map) = LayoutFor(info.dwVendorId, info.dwProductId, xinput);
        pad.Name = ProductString(path) ?? $"{pad.Layout} controller {info.dwVendorId:X4}:{info.dwProductId:X4}";
        if (!pad.ReadCaps()) { pad.Dispose(); return null; }
        pad._sony = SonyLayoutFor(info.dwVendorId, info.dwProductId);
        // On the cable the full report is what the pad sends anyway; on Bluetooth it has to be asked.
        if (pad._sony is { } sony && IsBluetooth(path)) EnableFullReports(path, sony, pad.Name);
        return pad;
    }

    private bool ReadCaps()
    {
        if (HidNative.HidP_GetCaps(_preparsed, out var caps) != HidNative.HIDP_STATUS_SUCCESS) return false;
        InputReportLength = caps.InputReportByteLength;
        _maxButtons = HidNative.HidP_MaxUsageListLength(HidNative.HidP_Input, HidNative.USAGE_PAGE_BUTTON, _preparsed);
        _maxGeneric = HidNative.HidP_MaxUsageListLength(HidNative.HidP_Input, HidNative.USAGE_PAGE_GENERIC, _preparsed);
        ButtonCount = (int)_maxButtons;
        MaxUsages = (int)Math.Max(1, Math.Max(_maxButtons, _maxGeneric));

        ushort n = caps.NumberInputValueCaps;
        if (n > 0)
        {
            var values = new HidNative.HIDP_VALUE_CAPS[n];
            if (HidNative.HidP_GetValueCaps(HidNative.HidP_Input, values, ref n, _preparsed) == HidNative.HIDP_STATUS_SUCCESS)
            {
                for (int i = 0; i < n; i++)
                {
                    var v = values[i];
                    if (v.UsagePage != HidNative.USAGE_PAGE_GENERIC) continue;
                    ushort first = v.UsageMin, last = v.IsRange != 0 ? v.UsageMax : v.UsageMin;
                    // An unsigned axis that uses every bit of its field (an Xbox pad's sticks and
                    // triggers: 16 bits, 0..65535) comes back from hid.dll with a logical maximum
                    // of -1, the top value read as signed. An inverted range is that, and means
                    // 0 to the field's full value: read as an empty range, every such axis was 0
                    // (Oct 9 2026, the Xbox pad's HID interface on the sign-in screen).
                    int min = v.LogicalMin, max = v.LogicalMax;
                    if (max < min && v.BitSize is > 0 and < 32) { min = 0; max = (1 << v.BitSize) - 1; }
                    for (int u = first; u <= last; u++)
                    {
                        if (u is not (X or Y or Z or Rx or Ry or Rz or Hat)) continue;
                        // The first declaration of an axis wins; a second is an alias or a
                        // second report we are not going to read.
                        _axes.TryAdd((ushort)u, new Axis(v.LinkCollection, min, max, v.BitSize, v.HasNull != 0, v.ReportID));
                    }
                }
            }
        }

        // Which report carries the sticks is the one we read; anything else the pad sends (a
        // DualSense on Bluetooth has an undescribed full-state report as well) is skipped.
        _reportId = _axes.TryGetValue(X, out var xa) ? xa.ReportId : (byte)0;

        /* Two conventions for the other four axes. Sony-shaped pads put the right stick on Z/Rz and
           the triggers on Rx/Ry; the rest put the right stick on Rx/Ry and, if they have analog
           triggers at all, share Z between them. Z and Rz together means the first. */
        _rightStickOnZ = _axes.ContainsKey(Z) && _axes.ContainsKey(Rz);
        _triggersOnRxRy = _rightStickOnZ && _axes.ContainsKey(Rx) && _axes.ContainsKey(Ry);
        // An Xbox pad's HID interface: the right stick on Rx/Ry and both triggers on one Z axis.
        _triggersOnZ = Layout == "xbox" && _axes.ContainsKey(Z) && !_rightStickOnZ;
        return _axes.ContainsKey(X) || _maxButtons > 0;
    }

    /// <summary>
    /// One report to an XInput state. False when the report is not the one the sticks live in.
    /// A Sony pad's full report is read by hand first, touchpad and all; anything else goes
    /// through the descriptor.
    /// </summary>
    public bool Parse(byte[] report, uint length, ushort[] usages, out NativeMethods.XINPUT_GAMEPAD pad, out TouchSample touch)
    {
        pad = default;
        touch = default;
        if (length == 0) return false;
        if (Direct) return ParseSteam(report, length, out pad, out touch);
        if (_sony is { } sony && ParseSony(sony, report, length, out pad, out touch)) return true;
        if (report[0] != _reportId) return false;

        ushort buttons = 0;
        byte lt = 0, rt = 0;

        // Buttons: the list of every pressed button number, mapped by position in the table.
        if (_maxButtons > 0)
        {
            uint count = Math.Min(_maxButtons, (uint)usages.Length);
            if (HidNative.HidP_GetUsages(HidNative.HidP_Input, HidNative.USAGE_PAGE_BUTTON, 0, usages, ref count, _preparsed, report, length)
                == HidNative.HIDP_STATUS_SUCCESS)
            {
                for (int i = 0; i < count; i++)
                {
                    int idx = usages[i] - 1;
                    var b = idx >= 0 && idx < _map.Length ? _map[idx] : PadButton.None;
                    switch (b)
                    {
                        case PadButton.A: buttons |= NativeMethods.XINPUT_GAMEPAD_A; break;
                        case PadButton.B: buttons |= NativeMethods.XINPUT_GAMEPAD_B; break;
                        case PadButton.X: buttons |= NativeMethods.XINPUT_GAMEPAD_X; break;
                        case PadButton.Y: buttons |= NativeMethods.XINPUT_GAMEPAD_Y; break;
                        case PadButton.LB: buttons |= NativeMethods.XINPUT_GAMEPAD_LEFT_SHOULDER; break;
                        case PadButton.RB: buttons |= NativeMethods.XINPUT_GAMEPAD_RIGHT_SHOULDER; break;
                        case PadButton.Back: buttons |= NativeMethods.XINPUT_GAMEPAD_BACK; break;
                        case PadButton.Start: buttons |= NativeMethods.XINPUT_GAMEPAD_START; break;
                        case PadButton.LS: buttons |= NativeMethods.XINPUT_GAMEPAD_LEFT_THUMB; break;
                        case PadButton.RS: buttons |= NativeMethods.XINPUT_GAMEPAD_RIGHT_THUMB; break;
                        case PadButton.Guide: buttons |= NativeMethods.XINPUT_GAMEPAD_GUIDE; break;
                        case PadButton.Share: buttons |= NativeMethods.XINPUT_GAMEPAD_SHARE; break;
                        // A digital trigger press is a full pull; the analog axis below can only raise it.
                        case PadButton.LT: lt = 255; break;
                        case PadButton.RT: rt = 255; break;
                    }
                }
            }
        }

        // A D-pad declared as four buttons rather than a hat switch.
        if (_maxGeneric > 0)
        {
            uint count = Math.Min(_maxGeneric, (uint)usages.Length);
            if (HidNative.HidP_GetUsages(HidNative.HidP_Input, HidNative.USAGE_PAGE_GENERIC, 0, usages, ref count, _preparsed, report, length)
                == HidNative.HIDP_STATUS_SUCCESS)
            {
                for (int i = 0; i < count; i++)
                    buttons |= usages[i] switch
                    {
                        DpadUp => NativeMethods.XINPUT_GAMEPAD_DPAD_UP,
                        DpadDown => NativeMethods.XINPUT_GAMEPAD_DPAD_DOWN,
                        DpadLeft => NativeMethods.XINPUT_GAMEPAD_DPAD_LEFT,
                        DpadRight => NativeMethods.XINPUT_GAMEPAD_DPAD_RIGHT,
                        _ => (ushort)0,
                    };
            }
        }

        // The hat switch: a direction index clockwise from up, or a value outside the range for
        // "released". Eight-way is usual; the arithmetic copes with four.
        if (_axes.TryGetValue(Hat, out var hat) && Raw(Hat, hat, report, length, out long h))
        {
            int steps = hat.Max - hat.Min + 1;
            if (h >= hat.Min && h <= hat.Max && steps > 0)
            {
                double deg = (h - hat.Min) * 360.0 / steps;
                if (deg >= 315 || deg <= 45) buttons |= NativeMethods.XINPUT_GAMEPAD_DPAD_UP;
                if (deg >= 45 && deg <= 135) buttons |= NativeMethods.XINPUT_GAMEPAD_DPAD_RIGHT;
                if (deg >= 135 && deg <= 225) buttons |= NativeMethods.XINPUT_GAMEPAD_DPAD_DOWN;
                if (deg >= 225 && deg <= 315) buttons |= NativeMethods.XINPUT_GAMEPAD_DPAD_LEFT;
            }
        }

        pad.wButtons = buttons;
        pad.sThumbLX = Stick(X, report, length, false);
        pad.sThumbLY = Stick(Y, report, length, true);
        pad.sThumbRX = Stick(_rightStickOnZ ? Z : Rx, report, length, false);
        pad.sThumbRY = Stick(_rightStickOnZ ? Rz : Ry, report, length, true);
        if (_triggersOnRxRy)
        {
            lt = Math.Max(lt, Trigger(Rx, report, length));
            rt = Math.Max(rt, Trigger(Ry, report, length));
        }
        else if (_triggersOnZ && Unit(Z, report, length) is { } z)
        {
            // Both triggers on one axis resting at its centre, the left pulling it up and the
            // right pulling it down, as DirectInput has always read these pads. Unverified on
            // this hardware (--hid-probe xbox prints it beside XInput's own reading); it reaches
            // only the boost button and a click bound to a trigger.
            lt = Math.Max(lt, (byte)Math.Round(Math.Clamp((z - .5) * 2, 0, 1) * 255));
            rt = Math.Max(rt, (byte)Math.Round(Math.Clamp((.5 - z) * 2, 0, 1) * 255));
        }
        pad.bLeftTrigger = lt;
        pad.bRightTrigger = rt;
        return true;
    }

    private bool Raw(ushort usage, Axis a, byte[] report, uint length, out long value)
    {
        value = 0;
        if (HidNative.HidP_GetUsageValue(HidNative.HidP_Input, HidNative.USAGE_PAGE_GENERIC, a.LinkCollection, usage, out uint raw, _preparsed, report, length)
            != HidNative.HIDP_STATUS_SUCCESS) return false;
        value = raw;
        // A signed axis comes back as its two's-complement bit pattern.
        if (a.Min < 0 && a.BitSize > 0 && a.BitSize < 32 && (value & (1L << (a.BitSize - 1))) != 0) value -= 1L << a.BitSize;
        return true;
    }

    /// <summary>0..1 along an axis, or null when the pad has no such axis.</summary>
    private double? Unit(ushort usage, byte[] report, uint length)
    {
        if (!_axes.TryGetValue(usage, out var a) || a.Max <= a.Min) return null;
        if (!Raw(usage, a, report, length, out long v)) return null;
        return Math.Clamp((v - a.Min) / (double)(a.Max - a.Min), 0, 1);
    }

    /// <summary>A stick axis as XInput reports it: -32768..32767, up and right positive.</summary>
    private short Stick(ushort usage, byte[] report, uint length, bool invert)
    {
        var t = Unit(usage, report, length);
        if (t is null) return 0;
        double v = t.Value * 2 - 1;
        if (invert) v = -v;   // HID's Y grows downwards; XInput's grows upwards
        return (short)Math.Round(Math.Clamp(v, -1, 1) * 32767);
    }

    private byte Trigger(ushort usage, byte[] report, uint length)
    {
        var t = Unit(usage, report, length);
        return t is null ? (byte)0 : (byte)Math.Round(t.Value * 255);
    }

    // ---- naming ----

    internal static string? DeviceName(IntPtr hDevice)
    {
        uint chars = 0;
        if (HidNative.GetRawInputDeviceInfo(hDevice, HidNative.RIDI_DEVICENAME, IntPtr.Zero, ref chars) != 0 || chars == 0) return null;
        var p = Marshal.AllocHGlobal((int)chars * 2 + 2);
        try
        {
            if (HidNative.GetRawInputDeviceInfo(hDevice, HidNative.RIDI_DEVICENAME, p, ref chars) == unchecked((uint)-1)) return null;
            return Marshal.PtrToStringUni(p);
        }
        finally { Marshal.FreeHGlobal(p); }
    }

    /// <summary>
    /// The device-interface path Raw Input names a device by, turned into the instance id the
    /// configuration manager uses: strip the prefix, drop the interface class, and the '#'s
    /// were '\'s. That is the id the Bluetooth battery lookup wants.
    /// </summary>
    private static string InstanceIdOf(string path)
    {
        var s = path;
        if (s.StartsWith(@"\\?\", StringComparison.Ordinal)) s = s.Substring(4);
        int guid = s.LastIndexOf("#{", StringComparison.Ordinal);
        if (guid > 0) s = s.Substring(0, guid);
        return s.Replace('#', '\\');
    }

    private static string? ProductString(string path)
    {
        try
        {
            using var h = HidNative.CreateFile(path, 0, HidNative.FILE_SHARE_READ | HidNative.FILE_SHARE_WRITE, IntPtr.Zero,
                HidNative.OPEN_EXISTING, 0, IntPtr.Zero);
            if (h.IsInvalid) return null;
            var sb = new StringBuilder(128);
            if (!HidNative.HidD_GetProductString(h, sb, (uint)sb.Capacity * 2)) return null;
            var name = sb.ToString().Trim();
            return name.Length > 0 ? name : null;
        }
        catch { return null; }
    }

    private static string? SerialString(string path)
    {
        try
        {
            using var h = HidNative.CreateFile(path, 0, HidNative.FILE_SHARE_READ | HidNative.FILE_SHARE_WRITE, IntPtr.Zero,
                HidNative.OPEN_EXISTING, 0, IntPtr.Zero);
            if (h.IsInvalid) return null;
            var sb = new StringBuilder(128);
            if (!HidNative.HidD_GetSerialNumberString(h, sb, (uint)sb.Capacity * 2)) return null;
            var serial = sb.ToString().Trim();
            return serial.Length > 0 ? serial : null;
        }
        catch { return null; }
    }

    public void Dispose()
    {
        if (_preparsed != IntPtr.Zero) { Marshal.FreeHGlobal(_preparsed); _preparsed = IntPtr.Zero; }
    }
}
