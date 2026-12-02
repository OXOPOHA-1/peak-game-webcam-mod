using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace PeakWebcam.Media
{
    // Proton cannot reliably expose V4L2 through DirectShow. This process adapter
    // uses an authenticated loopback service to own native Linux ffmpeg children.
    // The public streams remain identical to the Windows OwnedProcess contract.
    public sealed class LinuxBridgeProcess : IDisposable
    {
        public const string Prefix = "pwc-linux:";
        const int MaxPacket = 65536, OutputCapacity = 1024 * 1024;
        readonly string token;
        readonly int port;
        readonly TcpClient client;
        readonly NetworkStream network;
        readonly string job;
        readonly RingPipe output = new RingPipe(OutputCapacity);
        readonly StringBuilder errors = new StringBuilder();
        readonly object writeGate = new object();
        readonly byte[] sendHeader = new byte[5];
        readonly ManualResetEvent exited = new ManualResetEvent(false);
        readonly Thread reader;
        readonly InputPipe input;
        int stopped, disposed, exitCode = int.MinValue;
        public int Id { get; private set; }
        public Stream Input => input;
        public Stream Output => output;
        public bool Alive => Volatile.Read(ref stopped) == 0 && !exited.WaitOne(0);
        public int ExitCode => Volatile.Read(ref exitCode);
        public string Error { get { lock (errors) return errors.ToString(); } }

        public LinuxBridgeProcess(string descriptor, string args)
        {
            var info = new FileInfo(descriptor);
            if (!info.Exists) throw new IOException("Linux media service is not running. Start PEAK Webcam Media on Linux.");
            if (info.Length > 8192) throw new IOException("Invalid Linux bridge descriptor");
            var settings = JObject.Parse(File.ReadAllText(descriptor));
            if ((int?)settings["protocol"] != 1) throw new IOException("Linux media service protocol mismatch");
            port = (int?)settings["port"] ?? 0; token = (string)settings["token"] ?? "";
            if (port < 1024 || port > 65535 || token.Length != 64 || !IsHex(token)) throw new IOException("Invalid Linux media service endpoint");
            client = Connect(port);
            try
            {
                network = client.GetStream();
                WriteJson(network, new JObject { { "protocol", 1 }, { "token", token }, { "command", "start" }, { "args", args } });
                var response = ReadJson(network);
                if ((bool?)response["ok"] != true) throw new IOException((string)response["error"] ?? "Linux bridge rejected media operation");
                job = (string)response["job"] ?? ""; Id = (int?)response["pid"] ?? 0;
                if (job.Length != 32 || !IsHex(job)) throw new IOException("Invalid Linux media job");
                network.ReadTimeout = Timeout.Infinite;
                input = new InputPipe(this);
                reader = new Thread(ReadLoop) { IsBackground = true, Name = "PWC Linux bridge", Priority = ThreadPriority.BelowNormal }; reader.Start();
            }
            catch { client.Close(); throw; }
        }
        static bool IsHex(string s) { foreach (char c in s) if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F'))) return false; return true; }
        static TcpClient Connect(int port)
        {
            var c = new TcpClient { NoDelay = true, ReceiveTimeout = 5000, SendTimeout = 5000 };
            try { var task = c.ConnectAsync(IPAddress.Loopback, port); if (!task.Wait(3000)) throw new IOException("Linux media service is unavailable"); return c; }
            catch { c.Close(); throw; }
        }
        static void Exact(Stream s, byte[] bytes, int count)
        { int offset = 0; while (offset < count) { int n = s.Read(bytes, offset, count - offset); if (n == 0) throw new EndOfStreamException(); offset += n; } }
        static int I32(byte[] b, int o) => b[o] | b[o + 1] << 8 | b[o + 2] << 16 | b[o + 3] << 24;
        static void WriteJson(Stream s, JObject message)
        { byte[] data = Encoding.UTF8.GetBytes(message.ToString(Formatting.None)); if (data.Length > 16384) throw new IOException("Media request too long"); byte[] size = BitConverter.GetBytes(data.Length); s.Write(size, 0, 4); s.Write(data, 0, data.Length); s.Flush(); }
        static JObject ReadJson(Stream s)
        { var head = new byte[4]; Exact(s, head, 4); int size = BitConverter.ToInt32(head, 0); if (size < 2 || size > 16384) throw new IOException("Invalid media response"); var data = new byte[size]; Exact(s, data, size); return JObject.Parse(Encoding.UTF8.GetString(data)); }
        // Video packets are copied straight from the socket into the ring: no per-packet arrays,
        // so 16 Linux decoders do not reintroduce the per-frame garbage removed on Windows.
        void ReadLoop()
        {
            var decoder = Encoding.UTF8.GetDecoder(); var header = new byte[5]; byte[] text = null; char[] chars = null;
            try
            {
                while (Volatile.Read(ref stopped) == 0)
                {
                    Exact(network, header, 5); int length = I32(header, 1);
                    if (length < 0 || length > MaxPacket) throw new IOException("Linux bridge packet exceeds limit");
                    if (header[0] == 1) { if (!output.Fill(network, length)) break; }
                    else if (header[0] == 2)
                    {
                        if (text == null) { text = new byte[MaxPacket]; chars = new char[Encoding.UTF8.GetMaxCharCount(MaxPacket)]; }
                        Exact(network, text, length); int n = decoder.GetChars(text, 0, length, chars, 0, false);
                        lock (errors) { if (errors.Length > 65536) errors.Remove(0, errors.Length - 32768); errors.Append(chars, 0, n); }
                    }
                    else if (header[0] == 3 && length == 4) { Exact(network, header, 4); Volatile.Write(ref exitCode, I32(header, 0)); break; }
                    else throw new IOException("Unexpected Linux media packet");
                }
            }
            catch (Exception ex) { if (Volatile.Read(ref stopped) == 0) lock (errors) errors.AppendLine("Linux media connection: " + ex.Message); }
            finally { output.Complete(false); exited.Set(); }
        }
        void Send(byte kind, byte[] bytes, int offset, int count)
        {
            if (Volatile.Read(ref stopped) != 0) throw new ObjectDisposedException(nameof(LinuxBridgeProcess));
            lock (writeGate)
            {
                sendHeader[0] = kind; sendHeader[1] = (byte)count; sendHeader[2] = (byte)(count >> 8); sendHeader[3] = (byte)(count >> 16); sendHeader[4] = (byte)(count >> 24);
                network.Write(sendHeader, 0, 5); if (count > 0) network.Write(bytes, offset, count); network.Flush();
            }
        }
        public void SignalStop()
        {
            if (Interlocked.Exchange(ref stopped, 1) != 0) return;
            output.Complete(true);
            try { client.Client.Shutdown(SocketShutdown.Both); } catch { }
            client.Close();
        }
        public bool Reap(int timeout)
        {
            if (ExitCode != int.MinValue) { SignalStop(); return true; }
            SignalStop();
            try
            {
                using (var control = Connect(port)) using (var stream = control.GetStream())
                {
                    stream.ReadTimeout = Math.Max(1000, timeout + 1000);
                    WriteJson(stream, new JObject { { "protocol", 1 }, { "token", token }, { "command", "stop" }, { "job", job } });
                    var result = ReadJson(stream); return (bool?)result["reaped"] == true;
                }
            }
            catch { return false; }
        }
        public bool Wait(int milliseconds) => exited.WaitOne(milliseconds);
        public void FinishInput() { try { Send(11, null, 0, 0); } catch { } }
        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0) return;
            bool done = Reap(3000); reader.Join(2000); input.Dispose(); output.Dispose();
            if (!reader.IsAlive) exited.Dispose();
            if (!done) throw new IOException("Linux media process release could not be confirmed");
        }
        sealed class InputPipe : Stream
        {
            readonly LinuxBridgeProcess owner;
            internal InputPipe(LinuxBridgeProcess owner) { this.owner = owner; }
            public override void Write(byte[] buffer, int offset, int count) { while (count > 0) { int n = Math.Min(MaxPacket, count); owner.Send(10, buffer, offset, n); offset += n; count -= n; } }
            public override void Flush() { }
            protected override void Dispose(bool disposing) { if (disposing) owner.FinishInput(); base.Dispose(disposing); }
            public override bool CanRead => false; public override bool CanWrite => true; public override bool CanSeek => false;
            public override long Length => throw new NotSupportedException(); public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException(); public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException(); public override void SetLength(long value) => throw new NotSupportedException();
        }
        // Single producer (socket reader) / single consumer ring. The producer reads from the socket
        // into free space outside the lock; only it ever writes there, the consumer only reads filled bytes.
        sealed class RingPipe : Stream
        {
            readonly object gate = new object(); readonly byte[] ring;
            int head, count; bool completed;
            internal RingPipe(int capacity) { ring = new byte[capacity]; }
            internal bool Fill(Stream source, int length)
            {
                while (length > 0)
                {
                    int tail, space;
                    lock (gate) { while (!completed && count == ring.Length) Monitor.Wait(gate); if (completed) return false; tail = (head + count) % ring.Length; space = Math.Min(ring.Length - count, ring.Length - tail); }
                    int n = source.Read(ring, tail, Math.Min(space, length));
                    if (n == 0) throw new EndOfStreamException();
                    lock (gate) { if (completed) return false; count += n; Monitor.PulseAll(gate); }
                    length -= n;
                }
                return true;
            }
            internal void Complete(bool discard) { lock (gate) { completed = true; if (discard) { head = 0; count = 0; } Monitor.PulseAll(gate); } }
            public override int Read(byte[] target, int start, int wanted)
            {
                if (wanted == 0) return 0;
                lock (gate)
                {
                    while (count == 0 && !completed) Monitor.Wait(gate);
                    if (count == 0) return 0;
                    int n = Math.Min(wanted, Math.Min(count, ring.Length - head));
                    Buffer.BlockCopy(ring, head, target, start, n); head = (head + n) % ring.Length; count -= n;
                    Monitor.PulseAll(gate); return n;
                }
            }
            protected override void Dispose(bool disposing) { Complete(true); base.Dispose(disposing); }
            public override bool CanRead => true; public override bool CanWrite => false; public override bool CanSeek => false;
            public override long Length => throw new NotSupportedException(); public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override void Write(byte[] b, int o, int c) => throw new NotSupportedException(); public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException(); public override void SetLength(long value) => throw new NotSupportedException();
        }
    }
}
