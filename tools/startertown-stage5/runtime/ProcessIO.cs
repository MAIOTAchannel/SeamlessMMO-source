using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace Stage5Runtime
{
    // Pipe readers belong to the persistent per-component host, not the invoking SSH session.
    public static class ProcessIO
    {
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetNamedPipeServerProcessId(Microsoft.Win32.SafeHandles.SafePipeHandle pipe, out uint serverProcessId);
        [DllImport("shell32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern IntPtr CommandLineToArgvW(string commandLine, out int argumentCount);
        [DllImport("kernel32.dll")]
        private static extern IntPtr LocalFree(IntPtr memory);
        public static string[] SplitCommandLine(string commandLine)
        {
            int count; IntPtr memory = CommandLineToArgvW(commandLine, out count);
            if (memory == IntPtr.Zero) throw new InvalidDataException("Cannot parse owned host command line.");
            try {
                var result = new string[count];
                for (int i = 0; i < count; i++) result[i] = Marshal.PtrToStringUni(Marshal.ReadIntPtr(memory, i * IntPtr.Size));
                return result;
            } finally { LocalFree(memory); }
        }
        public static string RequestStop(string pipeName, int expectedProcessId, byte[] request)
        {
            if (!System.Text.RegularExpressions.Regex.IsMatch(pipeName, "^[A-Za-z0-9._-]{1,128}$") ||
                expectedProcessId <= 0 || request == null || request.Length == 0 || request.Length > 4096 || request[request.Length - 1] != 10)
                throw new InvalidDataException("Invalid private runtime control request bounds.");
            using (var deadline = new CancellationTokenSource(5000))
                return RequestStopAsync(pipeName, expectedProcessId, request, deadline.Token).GetAwaiter().GetResult();
        }
        private static async Task<string> RequestStopAsync(string pipeName, int expectedProcessId, byte[] request, CancellationToken cancellation)
        {
            using (var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous))
            {
                await pipe.ConnectAsync(5000, cancellation).ConfigureAwait(false);
                uint serverProcessId;
                // Bind the server process before disclosing a control token to the pipe endpoint.
                if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle, out serverProcessId) || serverProcessId != (uint)expectedProcessId)
                    throw new InvalidDataException("Private runtime control server process mismatch.");
                await pipe.WriteAsync(request, 0, request.Length, cancellation).ConfigureAwait(false);
                await pipe.FlushAsync(cancellation).ConfigureAwait(false);
                using (var reply = new MemoryStream())
                {
                    byte[] one = new byte[1];
                    while (reply.Length < 4096)
                    {
                        int count = await pipe.ReadAsync(one, 0, 1, cancellation).ConfigureAwait(false);
                        if (count == 0) throw new InvalidDataException("Private runtime control reply was truncated.");
                        reply.WriteByte(one[0]);
                        if (one[0] == 10) return new UTF8Encoding(false, true).GetString(reply.ToArray()).TrimEnd('\r', '\n');
                    }
                    throw new InvalidDataException("Private runtime control reply exceeds bounds.");
                }
            }
        }
        public static string Quote(string value)
        {
            if (value == null) throw new ArgumentNullException("value");
            var result = new StringBuilder("\""); int slashes = 0;
            foreach (char c in value)
            {
                if (c == '\\') { slashes++; continue; }
                if (c == '"') result.Append('\\', slashes * 2 + 1);
                else result.Append('\\', slashes);
                result.Append(c); slashes = 0;
            }
            return result.Append('\\', slashes * 2).Append('"').ToString();
        }
        public static Process Start(string file, string[] args, IDictionary environment, string directory)
        {
            var info = new ProcessStartInfo(file) {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true,
                RedirectStandardError = true, WorkingDirectory = directory
            };
            var quoted = new List<string>(); foreach (string arg in args) quoted.Add(Quote(arg));
            info.Arguments = string.Join(" ", quoted.ToArray());
            var remove = new List<string>();
            foreach (string key in info.EnvironmentVariables.Keys)
                foreach (string prefix in new[] {"AUTH_", "GATEWAY_", "ZONE_", "ZONEMANAGER_", "PROGRESS_", "POSTGRES_", "STARTERTOWN_", "SEAMLESS_", "ASPNETCORE_", "DOTNET_"})
                    if (key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) { remove.Add(key); break; }
            foreach (string key in remove) info.EnvironmentVariables.Remove(key);
            foreach (DictionaryEntry item in environment) info.EnvironmentVariables[(string)item.Key] = Convert.ToString(item.Value);
            var process = new Process { StartInfo = info }; process.Start(); return process;
        }
        public static string Redact(string line, string[] secrets)
        {
            foreach (string secret in secrets) if (!string.IsNullOrEmpty(secret)) line = line.Replace(secret, "[REDACTED]");
            return line;
        }
        public static Task Pump(StreamReader reader, string path, string[] secrets)
        {
            return Task.Run(() => {
                using (var output = new StreamWriter(path, true, new UTF8Encoding(false))) {
                    output.AutoFlush = true; string line;
                    while ((line = reader.ReadLine()) != null) {
                        // Bound one log per process attempt. Stop writing, continue draining the pipe.
                        if (output.BaseStream.Length < 10 * 1024 * 1024) output.WriteLine(Redact(line, secrets));
                    }
                }
            });
        }
        public static bool HasSan(System.Security.Cryptography.X509Certificates.X509Certificate2 certificate, string dns, byte[] ip)
        {
            foreach (var extension in certificate.Extensions) {
                if (extension.Oid.Value != "2.5.29.17") continue;
                byte[] raw = extension.RawData; int pos = 0;
                if (raw[pos++] != 0x30) return false; int length = ReadLength(raw, ref pos);
                int end = pos + length; bool foundDns = false, foundIp = false;
                while (pos < end) {
                    byte tag = raw[pos++]; int count = ReadLength(raw, ref pos);
                    if (pos + count > raw.Length) return false;
                    if (tag == 0x82) foundDns |= string.Equals(Encoding.ASCII.GetString(raw, pos, count), dns, StringComparison.OrdinalIgnoreCase);
                    if (tag == 0x87 && count == ip.Length) {
                        bool same = true; for (int i = 0; i < count; i++) same &= raw[pos + i] == ip[i]; foundIp |= same;
                    }
                    pos += count;
                }
                return foundDns && foundIp;
            }
            return false;
        }
        private static int ReadLength(byte[] raw, ref int pos) {
            int length = raw[pos++]; if (length < 128) return length;
            int count = length & 127; if (count > 4) throw new InvalidDataException("Invalid ASN length");
            length = 0; while (count-- > 0) length = (length << 8) | raw[pos++]; return length;
        }
    }
}
