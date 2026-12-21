using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using FluentModbus;

// Servidor Modbus TCP de TESTE (escravo 1). Uso:
//   dotnet run --project tools/CodeControl.ModbusTestServer -- [--port 1502] [--bind 127.0.0.1] [--seconds 0]
// Os valores são gerados por fórmulas simples e servem só para testar comunicação, nunca como dado real.
var port = ReadInt(args, "--port", 1502);
var seconds = ReadInt(args, "--seconds", 0);
var bind = IPAddress.Parse(ReadText(args, "--bind", "127.0.0.1"));
const byte Unit = 1;

using var server = new ModbusTcpServer();
server.AddUnit(Unit);
server.Start(new IPEndPoint(bind, port));
lock (server.Lock)
{
    WriteFloat(server.GetHoldingRegisterBuffer(Unit), 100, 80.0f, swapWords: false); // setpoint (gravável)
    WriteText(server.GetHoldingRegisterBuffer(Unit), 20, "TESTE-01", 5);
}

Console.WriteLine($"Servidor Modbus TCP de TESTE em {bind}:{port}, escravo {Unit}. Ctrl+C para sair.");
Console.WriteLine("Mapa: HR:0 Int16 temperatura×10 · HR:1 Float32 pressão (ABCD) · HR:3 Float32 vazão (CDAB) · HR:10 UInt16 contador");
Console.WriteLine("      HR:20#5 texto · HR:100 Float32 setpoint (gravável) · CO:0 bomba · CO:1 gravável · DI:0 alarme · IR:0 UInt16 tensão");

using var stop = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    stop.Cancel();
};
if (seconds > 0)
{
    stop.CancelAfter(TimeSpan.FromSeconds(seconds));
}

var started = DateTime.UtcNow;
ushort counter = 0;
try
{
    while (!stop.IsCancellationRequested)
    {
        var t = (DateTime.UtcNow - started).TotalSeconds;
        lock (server.Lock)
        {
            var holding = server.GetHoldingRegisterBuffer(Unit);
            BinaryPrimitives.WriteInt16BigEndian(holding, (short)Math.Round(800 + (50 * Math.Sin(t / 10))));
            WriteFloat(holding, 1, (float)(4 + (2 * Math.Sin(t / 7))), swapWords: false);
            WriteFloat(holding, 3, (float)(18 + (3 * Math.Cos(t / 5))), swapWords: true);
            BinaryPrimitives.WriteUInt16BigEndian(holding[20..], counter++);
            var coils = server.GetCoils(Unit);
            coils[0] = (byte)((coils[0] & ~1) | (((int)t / 5) % 2));
            server.GetDiscreteInputs(Unit)[0] = (byte)(((int)t / 7) % 2);
            BinaryPrimitives.WriteUInt16BigEndian(server.GetInputRegisterBuffer(Unit), (ushort)(220 + (3 * Math.Sin(t))));
        }

        await Task.Delay(500, stop.Token);
    }
}
catch (OperationCanceledException)
{
    // Ctrl+C ou --seconds
}

server.Stop();
Console.WriteLine("Servidor de teste encerrado.");

static void WriteFloat(Span<byte> holding, int register, float value, bool swapWords)
{
    Span<byte> bytes = stackalloc byte[4];
    BinaryPrimitives.WriteSingleBigEndian(bytes, value);
    if (swapWords)
    {
        bytes[2..].CopyTo(holding[(register * 2)..]);
        bytes[..2].CopyTo(holding[((register + 1) * 2)..]);
    }
    else
    {
        bytes.CopyTo(holding[(register * 2)..]);
    }
}

static void WriteText(Span<byte> holding, int register, string text, int registers)
{
    var target = holding.Slice(register * 2, registers * 2);
    target.Clear();
    System.Text.Encoding.ASCII.GetBytes(text).AsSpan(0, Math.Min(text.Length, target.Length)).CopyTo(target);
}

static int ReadInt(string[] args, string name, int fallback) =>
    int.TryParse(ReadText(args, name, string.Empty), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : fallback;

static string ReadText(string[] args, string name, string fallback)
{
    var index = Array.IndexOf(args, name);
    return index >= 0 && index + 1 < args.Length ? args[index + 1] : fallback;
}
