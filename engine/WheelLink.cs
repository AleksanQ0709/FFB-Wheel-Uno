using System.Diagnostics;
using System.IO.Ports;

namespace FFBWheel;

public readonly record struct WheelState(int Offset, int Gas, int Brake, byte Status, double ReceivedAtSec);

/// <summary>Incremental parser for the wheel -> host binary protocol v2.</summary>
public sealed class WheelFrameParser
{
    public const byte Sync0 = 0x5A;
    public const byte Sync1 = 0xA5;
    private const int MaxPayload = 16;

    private readonly byte[] _buf = new byte[4 + MaxPayload + 1];
    private int _len;

    public bool TryFeed(byte c, out byte type, out byte[] payload)
    {
        type = 0;
        payload = Array.Empty<byte>();

        if (_len == 0)
        {
            if (c == Sync0) _buf[_len++] = c;
            return false;
        }
        if (_len == 1)
        {
            if (c == Sync1) _buf[_len++] = c;
            else if (c != Sync0) _len = 0;
            return false;
        }

        if (_len < _buf.Length) _buf[_len++] = c;
        else { _len = 0; return false; }

        if (_len == 4 && _buf[3] > MaxPayload)
        {
            _len = 0;
            return false;
        }
        if (_len >= 4)
        {
            int expected = 5 + _buf[3];
            if (_len == expected)
            {
                byte crc = WheelLink.Crc8(_buf, 2, 2 + _buf[3]);
                bool ok = crc == _buf[expected - 1];
                if (ok)
                {
                    type = _buf[2];
                    payload = new byte[_buf[3]];
                    Array.Copy(_buf, 4, payload, 0, payload.Length);
                }
                _len = 0;
                return ok;
            }
        }
        return false;
    }
}

/// <summary>
/// Binary serial link to the Arduino firmware (see firmware/FFBWheel/protocol.h).
/// </summary>
public sealed class WheelLink : IDisposable
{
    public const int BaudRate = 500000;
    public const byte H2W_FORCE = 0x01;
    public const byte H2W_CONFIG = 0x02;
    public const byte H2W_COMMAND = 0x03;
    public const byte W2H_STATE = 0x81;
    public const byte W2H_INFO = 0x82;
    public const byte CMD_CENTER = 1;
    public const byte CMD_MOTOR_ENABLE = 2;
    public const byte CMD_MOTOR_DISABLE = 3;
    public const byte CMD_REQUEST_INFO = 4;

    private readonly Stopwatch _clock;
    private readonly object _writeLock = new();
    private readonly WheelFrameParser _parser = new();
    private SerialPort? _port;
    private Thread? _reader;
    private volatile bool _running;

    public event Action<WheelState>? StateReceived;
    public event Action<string>? InfoReceived;
    public event Action<string>? Log;

    public string PortName { get; private set; } = "";
    public string FirmwareInfo { get; private set; } = "";
    public int StateFrames { get; private set; }
    public int InfoFrames { get; private set; }
    public int CrcErrors { get; private set; }
    public bool IsOpen => _port?.IsOpen == true;

    public WheelLink(Stopwatch clock)
    {
        _clock = clock;
    }

    // ------------------------------------------------------------------ discovery

    /// <summary>
    /// Scans all COM ports for a responding wheel. Opening an Arduino resets it, so every
    /// port gets up to perPortTimeoutMs (bootloader + firmware hello take ~2 s).
    /// </summary>
    public static string? AutoDetect(int perPortTimeoutMs, Action<string>? log)
    {
        foreach (string name in SerialPort.GetPortNames().Distinct().OrderBy(p => p.Length).ThenBy(p => p))
        {
            if (TryProbe(name, perPortTimeoutMs)) return name;
            log?.Invoke($"[link] {name}: устройство не ответило");
        }
        return null;
    }

    public static bool TryProbe(string portName, int timeoutMs)
    {
        try
        {
            using var sp = new SerialPort(portName, BaudRate, Parity.None, 8, StopBits.One)
            {
                ReadTimeout = 100,
                WriteTimeout = 200,
                DtrEnable = true,
                RtsEnable = true,
            };
            sp.Open();
            var parser = new WheelFrameParser();
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < timeoutMs)
            {
                try
                {
                    int b = sp.ReadByte();
                    if (b < 0) continue;
                    if (parser.TryFeed((byte)b, out byte type, out _) && (type == W2H_STATE || type == W2H_INFO))
                    {
                        sp.Close();
                        return true;
                    }
                }
                catch (TimeoutException)
                {
                }
            }
            sp.Close();
        }
        catch (Exception)
        {
        }
        return false;
    }

    // ------------------------------------------------------------------ lifecycle

    public void Open(string portName)
    {
        Close();
        var sp = new SerialPort(portName, BaudRate, Parity.None, 8, StopBits.One)
        {
            ReadTimeout = 50,
            WriteTimeout = 100,
            DtrEnable = true,
            RtsEnable = true,
            ReadBufferSize = 4096,
            WriteBufferSize = 2048,
        };
        sp.Open();
        _port = sp;
        PortName = portName;
        StateFrames = 0;
        InfoFrames = 0;
        CrcErrors = 0;
        _running = true;
        _reader = new Thread(ReaderLoop) { IsBackground = true, Name = "WheelSerialReader" };
        _reader.Start();
    }

    private void ReaderLoop()
    {
        var sp = _port;
        if (sp == null) return;
        var buffer = new byte[512];
        while (_running)
        {
            int n;
            try
            {
                n = sp.Read(buffer, 0, buffer.Length);
            }
            catch (TimeoutException)
            {
                continue;
            }
            catch (Exception ex)
            {
                if (_running) Log?.Invoke($"[link] Ошибка чтения {PortName}: {ex.Message}");
                break;
            }

            for (int i = 0; i < n; i++)
            {
                if (!_parser.TryFeed(buffer[i], out byte type, out byte[] payload)) continue;
                switch (type)
                {
                    case W2H_STATE when payload.Length >= 9:
                    {
                        int offset = BitConverter.ToInt32(payload, 0);
                        int gas = BitConverter.ToUInt16(payload, 4);
                        int brake = BitConverter.ToUInt16(payload, 6);
                        byte status = payload[8];
                        StateFrames++;
                        StateReceived?.Invoke(new WheelState(offset, gas, brake, status, _clock.Elapsed.TotalSeconds));
                        break;
                    }
                    case W2H_INFO when payload.Length >= 4:
                    {
                        InfoFrames++;
                        FirmwareInfo = $"v{payload[1]}.{payload[2]} (proto {payload[0]})";
                        InfoReceived?.Invoke(FirmwareInfo);
                        break;
                    }
                    default:
                        CrcErrors++;
                        break;
                }
            }
        }
    }

    // ------------------------------------------------------------------ TX

    public static byte Crc8(ReadOnlySpan<byte> data)
    {
        byte crc = 0;
        foreach (byte b in data)
        {
            crc ^= b;
            for (int bit = 0; bit < 8; bit++)
                crc = (byte)((crc & 0x80) != 0 ? (crc << 1) ^ 0x07 : crc << 1);
        }
        return crc;
    }

    public static byte Crc8(byte[] buf, int offset, int count) => Crc8(buf.AsSpan(offset, count));

    private bool SendFrame(byte type, ReadOnlySpan<byte> payload)
    {
        if (payload.Length > 16) return false;
        lock (_writeLock)
        {
            var sp = _port;
            if (sp == null || !sp.IsOpen) return false;
            var frame = new byte[5 + payload.Length];
            frame[0] = 0xA5;
            frame[1] = 0x5A;
            frame[2] = type;
            frame[3] = (byte)payload.Length;
            payload.CopyTo(frame.AsSpan(4));
            frame[4 + payload.Length] = Crc8(frame.AsSpan(2, 2 + payload.Length));
            try
            {
                sp.Write(frame, 0, frame.Length);
                return true;
            }
            catch
            {
                return false;
            }
        }
    }

    /// <summary>Sends the force command. perMille is -1000..+1000, enable drives the motor.</summary>
    public bool SendForce(short perMille, bool enable)
    {
        Span<byte> p = stackalloc byte[4];
        p[0] = (byte)(perMille & 0xFF);
        p[1] = (byte)((perMille >> 8) & 0xFF);
        p[2] = (byte)(enable ? 1 : 0);
        p[3] = 0;
        return SendFrame(H2W_FORCE, p);
    }

    public bool SendConfig(int limitCounts, int maxPwm, bool motorInvert, bool encoderInvert, int minPwm, int stopKp100)
    {
        Span<byte> p = stackalloc byte[12];
        BitConverter.TryWriteBytes(p.Slice(0, 4), limitCounts);
        p[4] = (byte)(maxPwm & 0xFF);
        p[5] = (byte)((maxPwm >> 8) & 0xFF);
        p[6] = (byte)(motorInvert ? 1 : 0);
        p[7] = (byte)(encoderInvert ? 1 : 0);
        p[8] = (byte)Math.Clamp(minPwm, 0, 255);
        p[9] = (byte)Math.Clamp(stopKp100, 0, 255);
        p[10] = 0;
        p[11] = 0;
        return SendFrame(H2W_CONFIG, p);
    }

    public bool SendCommand(byte command)
    {
        Span<byte> p = stackalloc byte[1];
        p[0] = command;
        return SendFrame(H2W_COMMAND, p);
    }

    // ------------------------------------------------------------------ teardown

    public void Close()
    {
        _running = false;
        var sp = _port;
        _port = null;
        if (sp != null)
        {
            try { if (sp.IsOpen) sp.Close(); } catch { }
            try { sp.Dispose(); } catch { }
        }
        var reader = _reader;
        _reader = null;
        if (reader != null && reader != Thread.CurrentThread)
        {
            try { reader.Join(300); } catch { }
        }
    }

    public void Dispose() => Close();
}
