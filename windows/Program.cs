using HIDMaestro;
using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;

const int UdpPort = 46000;
const int UdpFfbPort = 46001;
const int EncoderHalfRange = 870;
const int EncoderFullRange = 1740;
const int GasMin = 150, GasMax = 950;
const int BrakeMin = 90, BrakeMax = 950;

static float Clamp01(float x) => Math.Clamp(x, 0.0f, 1.0f);

static string ReportName(HMOutputSource source, byte reportId)
{
    if (source == HMOutputSource.HidFeature && reportId == 0x11)
        return "PID Create New Effect (FEATURE)";
    if (source != HMOutputSource.HidOutput)
        return "Other output";

    return reportId switch
    {
        0x11 => "PID Set Effect",
        0x12 => "PID Set Envelope",
        0x13 => "PID Set Condition",
        0x14 => "PID Set Periodic",
        0x15 => "PID Set Constant Force",
        0x16 => "PID Set Ramp Force",
        0x17 => "PID Custom Force Data",
        0x18 => "PID Download Force Sample",
        0x1A => "PID Effect Operation",
        0x1B => "PID Block Free",
        0x1C => "PID Device Control",
        0x1D => "PID Device Gain",
        0x1E => "PID Set Custom Force",
        _ => "Unknown HID output"
    };
}

string IsoNow() => DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss.fff", CultureInfo.InvariantCulture);
string F(float value, string format = "F3") => value.ToString(format, CultureInfo.InvariantCulture);

var outputLog = new ConcurrentQueue<string>();
var logDirectory = Path.Combine(Directory.GetCurrentDirectory(), "logs");
Directory.CreateDirectory(logDirectory);
var sessionId = DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);
var logPath = Path.Combine(logDirectory, $"ffb_{sessionId}.log");
var inputCsvPath = Path.Combine(logDirectory, $"inputs_{sessionId}.csv");

using var logWriter = new StreamWriter(
    new FileStream(logPath, FileMode.CreateNew, FileAccess.Write, FileShare.ReadWrite),
    new UTF8Encoding(encoderShouldEmitUTF8Identifier: false))
{
    AutoFlush = true
};

using var inputWriter = new StreamWriter(
    new FileStream(inputCsvPath, FileMode.CreateNew, FileAccess.Write, FileShare.ReadWrite),
    new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

inputWriter.WriteLine("timestamp_local,encoder,delta_counts,steering_deg,gas_adc,brake_adc,gas_pct,brake_pct");

void Log(string message)
{
    string line = $"{DateTime.Now.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture)} {message}";
    Console.WriteLine(line);
    logWriter.WriteLine(line);
}

Console.WriteLine("DIY Formula EX - HID PID virtual wheel + FFB recorder");
Console.WriteLine($"FFB log:    {logPath}");
Console.WriteLine($"Input CSV:  {inputCsvPath}");
Console.WriteLine("Close BeamNG first; press Q for a graceful exit.");
Console.WriteLine();

using var context = new HMContext();
Log("Checking/installing HIDMaestro driver...");
context.InstallDriver();

var descriptor = new HidDescriptorBuilder()
    .Joystick()
    .AddStick("Left", bits: 16)
    .AddStick("Right", bits: 16)
    .AddButtons(8)
    .AddHat()
    .AddPidFfbBlock();

var profile = new HMProfileBuilder()
    .Id("diy-formula-ex-ffb")
    .Name("DIY Formula EX FFB")
    .Vendor("DIY")
    .Vid(0x1209)
    .Pid(0xF001)
    .ProductString("DIY Formula EX FFB")
    .ManufacturerString("DIY Workshop")
    .Type("flightstick")
    .Connection("usb")
    .FromDescriptorBuilder(descriptor)
    .Build();

Log("Creating virtual controller...");
using var wheel = context.CreateController(profile, "diy-formula-ex-ffb");
Log($"Virtual controller created: transportIndex={wheel.TransportIndex}; backend={wheel.Backend}; driver={wheel.DriverVersion}");

// ОДИН постоянный UDP-клиент для FFB
using var ffbSender = new UdpClient();
var ffbRemote = new IPEndPoint(IPAddress.Loopback, UdpFfbPort);

wheel.OutputReceived += (_, packet) =>
{
    try
    {
        string dataHex = Convert.ToHexString(packet.Data.Span);
        string name = ReportName(packet.Source, packet.ReportId);
        outputLog.Enqueue($"FFB_RAW source={packet.Source} rid=0x{packet.ReportId:X2} name=\"{name}\" len={packet.Data.Length} data={dataHex}");

        // Ловим Constant Force (0x15), Periodic (0x14) и Ramp (0x16)
        if ((packet.ReportId == 0x15 || packet.ReportId == 0x14 || packet.ReportId == 0x16) && packet.Data.Length >= 3)
        {
            short magnitude = (short)(packet.Data.Span[1] | (packet.Data.Span[2] << 8));
            byte[] ffbData = Encoding.ASCII.GetBytes(magnitude.ToString());
            ffbSender.Send(ffbData, ffbData.Length, ffbRemote);
        }
    }
    catch (Exception ex)
    {
        outputLog.Enqueue($"FFB_HANDLER_ERROR {ex.GetType().Name}: {ex.Message}");
    }
};

wheel.OutputDecoded += (_, decoded) =>
{
    try { outputLog.Enqueue($"EXT_OUTPUT_DECODED {decoded}"); }
    catch (Exception ex) { outputLog.Enqueue($"DECODED_HANDLER_ERROR {ex.GetType().Name}: {ex.Message}"); }
};

wheel.PublishPidPool(ramPoolSize: 0x0400, simultaneousEffectsMax: 16, deviceManagedPool: false, sharedParameterBlocks: false);
wheel.PublishPidState(effectBlockIndex: 0, flags: PidStateFlags.ActuatorsEnabled | PidStateFlags.ActuatorPower);

Log("Virtual device is live. Check joy.cpl for 'DIY Formula EX FFB'.");
Log($"UDP input: 127.0.0.1:{UdpPort}");
Log($"UDP FFB output: 127.0.0.1:{UdpFfbPort}");
Log("Bindings in BeamNG: Steering=X, Throttle=Z, Brake=Rz.");

using var udp = new UdpClient(UdpPort);
udp.Client.ReceiveTimeout = 30;
var remote = new IPEndPoint(IPAddress.Any, 0);

int? center = null;
int? latestEncoder = null;
long lastPacketMs = Environment.TickCount64;
long lastInputLogMs = 0;
long lastCsvFlushMs = 0;
bool hadStream = false;
bool running = true;

var axes = new Dictionary<HMAxis, float>
{
    [HMAxis.X] = 0.5f, [HMAxis.Y] = 0.5f, [HMAxis.Z] = 0.0f, [HMAxis.Rz] = 0.0f
};

void DrainOutputLog()
{
    int count = 0;
    while (outputLog.TryDequeue(out var line) && count < 10) { Log(line); count++; }
}

void SubmitNeutral()
{
    axes[HMAxis.X] = 0.5f; axes[HMAxis.Y] = 0.5f; axes[HMAxis.Z] = 0.0f; axes[HMAxis.Rz] = 0.0f;
    var neutral = new HMGamepadState { Axes = axes };
    wheel.SubmitState(in neutral);
}

Console.CancelKeyPress += (_, e) => { e.Cancel = true; running = false; };

try
{
    while (running)
    {
        DrainOutputLog();

        try
        {
            while (Console.KeyAvailable)
            {
                var key = Console.ReadKey(intercept: true).Key;
                if (key == ConsoleKey.Q) { running = false; break; }
                if (key == ConsoleKey.C && latestEncoder.HasValue) { center = latestEncoder.Value; Log($"CENTER_SET encoder={center.Value}"); }
            }
        }
        catch (InvalidOperationException) { }

        if (!running) break;

        try
        {
            while (udp.Available > 0)
            {
                byte[] packet = udp.Receive(ref remote);
                string[] fields = Encoding.ASCII.GetString(packet).Trim().Split(',', StringSplitOptions.TrimEntries);

                if (fields.Length != 3 || !int.TryParse(fields[0], out int encoder) || !int.TryParse(fields[1], out int gasRaw) || !int.TryParse(fields[2], out int brakeRaw)) continue;

                latestEncoder = encoder;
                center ??= encoder;

                int delta = Math.Clamp(encoder - center.Value, -EncoderHalfRange, EncoderHalfRange);
                float steering = Clamp01((delta + EncoderHalfRange) / (float)EncoderFullRange);
                float gas = Clamp01((gasRaw - GasMin) / (float)(GasMax - GasMin));
                float brake = Clamp01((brakeRaw - BrakeMin) / (float)(BrakeMax - BrakeMin));
                float angleDeg = delta * 900.0f / EncoderFullRange;

                axes[HMAxis.X] = steering; axes[HMAxis.Y] = 0.5f; axes[HMAxis.Z] = gas; axes[HMAxis.Rz] = brake;
                var state = new HMGamepadState { Axes = axes };
                wheel.SubmitState(in state);

                inputWriter.WriteLine($"{IsoNow()},{encoder},{delta},{F(angleDeg, "F2")},{gasRaw},{brakeRaw},{F(gas * 100.0f, "F2")},{F(brake * 100.0f, "F2")}");

                lastPacketMs = Environment.TickCount64;
                hadStream = true;

                if (lastPacketMs - lastInputLogMs >= 1000)
                {
                    Log($"INPUT angle={F(angleDeg, "F1")}deg gas={F(gas * 100.0f, "F1")}% brake={F(brake * 100.0f, "F1")}%");
                    lastInputLogMs = lastPacketMs;
                }
            }
        }
        catch (SocketException ex) when (ex.SocketErrorCode == SocketError.TimedOut || ex.SocketErrorCode == SocketError.WouldBlock) { }

        if (Environment.TickCount64 - lastCsvFlushMs > 1000) { inputWriter.Flush(); lastCsvFlushMs = Environment.TickCount64; }

        if (hadStream && Environment.TickCount64 - lastPacketMs > 300)
        {
            SubmitNeutral(); hadStream = false; Log("INPUT_TIMEOUT axes set to neutral.");
        }

        Thread.Sleep(1);
    }
}
catch (Exception ex) { Log($"FATAL ERROR: {ex.Message}"); }
finally
{
    SubmitNeutral(); DrainOutputLog(); inputWriter.Flush();
    Log("Graceful shutdown: neutral input submitted; disposing virtual controller.");
}