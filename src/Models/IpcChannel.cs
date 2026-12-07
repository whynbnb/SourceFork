using System;
using System.IO;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace SourceFork.Models
{
    public class IpcChannel : IDisposable
    {
        public bool IsFirstInstance { get; private set; }

        public event Action<string> MessageReceived;

        public IpcChannel()
        {
            IsFirstInstance = false;

            var lockFile = GetLockFilePath();
            _lockFilePath = lockFile.Path;

            try
            {
                // OpenOrCreate + FileShare.None is the actual single-instance lock:
                // another running process keeps the file open, so the second open fails.
                _singletonLock = new FileStream(_lockFilePath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                _ownsLock = true;
                IsFirstInstance = true;

                if (OperatingSystem.IsLinux() && lockFile.NeedChangePermissions)
                {
                    // Lock files in XDG_RUNTIME_DIR should not be readable by other users.
                    // A failure here must not turn this process into a "second instance".
                    try
                    {
                        File.SetUnixFileMode(_lockFilePath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                    }
                    catch (Exception e)
                    {
                        Console.Error.WriteLine($"Failed to set IPC lock permissions: {e}");
                    }
                }
            }
            catch (IOException)
            {
                // The lock is held by an existing instance.
                IsFirstInstance = false;
            }
            catch (Exception e)
            {
                // A read-only config directory or a broken runtime dir is not proof that
                // another instance is running. Starting the app is more useful than
                // silently exiting with no window.
                Console.Error.WriteLine($"Failed to create IPC lock '{_lockFilePath}': {e}");
                IsFirstInstance = true;
                _ownsLock = false;
            }

            if (IsFirstInstance && _ownsLock)
            {
                try
                {
                    _server = new NamedPipeServerStream(
                        GetPipeName(),
                        PipeDirection.In,
                        -1,
                        PipeTransmissionMode.Byte,
                        PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                    _cancellationTokenSource = new CancellationTokenSource();
                    Task.Run(StartServer);
                }
                catch (Exception e)
                {
                    // IPC is a convenience; a failure must not prevent the app from running.
                    Console.Error.WriteLine($"Failed to create IPC server: {e}");
                    _server = null;
                }
            }
        }

        public bool SendToFirstInstance(string cmd)
        {
            try
            {
                using (var client = new NamedPipeClientStream(".", GetPipeName(), PipeDirection.Out, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly))
                {
                    client.Connect(1000);
                    if (!client.IsConnected)
                        return false;

                    using (var writer = new StreamWriter(client))
                    {
                        writer.WriteLine(cmd);
                        writer.Flush();
                    }

                    if (OperatingSystem.IsWindows())
                        client.WaitForPipeDrain();
                    else
                        Thread.Sleep(1000);

                    return true;
                }
            }
            catch (Exception e)
            {
                Console.Error.WriteLine($"Failed to send command to the running instance: {e}");
                return false;
            }
        }

        public void Dispose()
        {
            _cancellationTokenSource?.Cancel();
            _server?.Dispose();
            _singletonLock?.Dispose();

            if (_ownsLock && File.Exists(_lockFilePath))
            {
                try
                {
                    File.Delete(_lockFilePath);
                }
                catch
                {
                    // Ignore cleanup failures.
                }
            }
        }

        private LockFile GetLockFilePath()
        {
            // On Windows and macOS, we can use the cache directory for the lock file.
            if (!OperatingSystem.IsLinux())
                return new LockFile(Path.Combine(Native.OS.BasicDirectories.CacheDir, "process.lock"), false);

            // On Linux, we should first check if the app is running in portable mode.
            var appImage = Environment.GetEnvironmentVariable("APPIMAGE");
            if (!string.IsNullOrEmpty(appImage) && File.Exists(appImage))
            {
                var portableDir = Path.Combine(Path.GetDirectoryName(appImage)!, "data");
                if (Directory.Exists(portableDir))
                    return new LockFile(Path.Combine(portableDir, "process.lock"), false);
            }

            // If not in portable mode, we should use the XDG_RUNTIME_DIR environment variable for the lock file.
            var runtimeDir = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
            if (string.IsNullOrEmpty(runtimeDir) || !Directory.Exists(runtimeDir))
                return new LockFile(Path.Combine(Native.OS.BasicDirectories.CacheDir, "process.lock"), false);

            return new LockFile(Path.Combine(runtimeDir, "sourcefork.instance.lock"), true);
        }

        private string GetPipeName()
        {
            // SourceFork does not support multiple instances on macOS, so we can use a fixed pipe name for macOS.
            if (OperatingSystem.IsMacOS())
                return "SourceFork";

            // Windows and Linux can have multiple instances of SourceFork running (portable-mode), so we need to generate a unique pipe name based on the data directory.
            var dataDir = Native.OS.BasicDirectories.CacheDir.Replace('\\', '/').TrimEnd('/');
            var hashStr = $"{Environment.UserName}_{dataDir}";
            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(hashStr))).Substring(0, 10);
            return $"SG_{hash}";
        }

        private async void StartServer()
        {
            using var reader = new StreamReader(_server);

            while (!_cancellationTokenSource.IsCancellationRequested)
            {
                try
                {
                    await _server.WaitForConnectionAsync(_cancellationTokenSource.Token);

                    if (!_cancellationTokenSource.IsCancellationRequested)
                    {
                        var line = await reader.ReadToEndAsync(_cancellationTokenSource.Token);
                        MessageReceived?.Invoke(line.Trim());
                    }

                    _server.Disconnect();
                }
                catch
                {
                    if (!_cancellationTokenSource.IsCancellationRequested && _server.IsConnected)
                        _server.Disconnect();
                }
            }
        }

        private record LockFile(string Path, bool NeedChangePermissions);

        private string _lockFilePath = null;
        private bool _ownsLock = false;
        private FileStream _singletonLock = null;
        private NamedPipeServerStream _server = null;
        private CancellationTokenSource _cancellationTokenSource = null;
    }
}
