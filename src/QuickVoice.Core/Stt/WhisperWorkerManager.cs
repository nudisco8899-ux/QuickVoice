using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

namespace QuickVoice.Core.Stt;

/// <summary>
/// ローカル ASR ワーカー（whisper-server.exe 子プロセス）のライフサイクル管理。
/// - 遅延ロード: 初回ローカル認識時のみ起動（通常待機時はメモリ/VRAM 0）。
/// - 動的ポート: 127.0.0.1 の空きポートを自動割当。
/// - アイドル解放: 最終利用から既定 5 分（変更可）でプロセスごと終了して確実にメモリ解放。
/// - イベント解放 / ハング強制終了: ReleaseNow() で即座にプロセスツリー終了し、次回再起動可能に戻す。
/// </summary>
public sealed class WhisperWorkerManager : IDisposable
{
    private readonly SemaphoreSlim _lifecycleLock = new(1, 1);
    private readonly HttpClient _healthClient = new() { Timeout = TimeSpan.FromSeconds(1) };

    private Process? _process;
    private int _port;
    private DateTime _lastUsedUtc = DateTime.MinValue;
    private System.Threading.Timer? _idleTimer;
    private bool _disposed;

    public string WhisperServerPath { get; set; }
    public string ModelPath { get; set; }
    public int Threads { get; set; } = 6;
    public int IdleUnloadMinutes { get; set; } = 5;
    public bool UseGpu { get; set; } = false;

    public bool IsRunning => _process is { HasExited: false };
    public int CurrentPort => _port;
    public event Action<bool, string>? WorkerStateChanged;

    public WhisperWorkerManager(string whisperServerPath, string modelPath)
    {
        WhisperServerPath = whisperServerPath;
        ModelPath = modelPath;
    }

    public async Task<Uri> EnsureRunningAsync(CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        await _lifecycleLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_process is { HasExited: false } && _port > 0)
            {
                TouchUnsafe();
                return new Uri($"http://127.0.0.1:{_port}/inference");
            }

            KillUnsafe("再起動前クリーンアップ");

            if (!File.Exists(WhisperServerPath))
                throw new FileNotFoundException($"whisper-server.exe が見つかりません: {WhisperServerPath}");
            if (!File.Exists(ModelPath))
                throw new FileNotFoundException($"Whisper モデルが見つかりません: {ModelPath}");

            _port = GetFreeLoopbackPort();
            string gpuArg = UseGpu ? "" : "--no-gpu";
            string args = $"-m \"{ModelPath}\" --host 127.0.0.1 --port {_port} -l ja -t {Math.Clamp(Threads, 1, 12)} {gpuArg} -sns";

            var psi = new ProcessStartInfo
            {
                FileName = WhisperServerPath,
                Arguments = args,
                WorkingDirectory = Path.GetDirectoryName(WhisperServerPath) ?? Environment.CurrentDirectory,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };

            var proc = Process.Start(psi)
                ?? throw new InvalidOperationException("whisper-server.exe の起動に失敗しました。");

            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();
            _process = proc;

            WorkerStateChanged?.Invoke(true, $"ローカルワーカー起動中 (port {_port})...");

            var deadline = DateTime.UtcNow.AddSeconds(20);
            bool ready = false;
            while (DateTime.UtcNow < deadline)
            {
                ct.ThrowIfCancellationRequested();
                if (proc.HasExited)
                    throw new InvalidOperationException($"whisper-server.exe が起動直後に終了しました (exit={proc.ExitCode})。");

                try
                {
                    using var resp = await _healthClient.GetAsync($"http://127.0.0.1:{_port}/", ct).ConfigureAwait(false);
                    ready = true;
                    break;
                }
                catch (HttpRequestException)
                {
                    await Task.Delay(100, ct).ConfigureAwait(false);
                }
                catch (TaskCanceledException) when (!ct.IsCancellationRequested)
                {
                    await Task.Delay(100, ct).ConfigureAwait(false);
                }
            }

            if (!ready)
            {
                KillUnsafe("起動タイムアウト");
                throw new TimeoutException("whisper-server.exe の起動待機がタイムアウトしました。");
            }

            TouchUnsafe();
            WorkerStateChanged?.Invoke(true, $"ローカルワーカー稼働中 (port {_port})");
            return new Uri($"http://127.0.0.1:{_port}/inference");
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    public void Touch()
    {
        if (!_lifecycleLock.Wait(50)) return;
        try { TouchUnsafe(); }
        finally { _lifecycleLock.Release(); }
    }

    public void ReleaseNow(string reason)
    {
        if (_disposed) return;
        _lifecycleLock.Wait();
        try
        {
            if (_process != null)
                KillUnsafe(reason);
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    public double GetWorkingSetMb()
    {
        try
        {
            var p = _process;
            if (p == null || p.HasExited) return 0;
            p.Refresh();
            return Math.Round(p.WorkingSet64 / (1024.0 * 1024.0), 1);
        }
        catch { return 0; }
    }

    private void TouchUnsafe()
    {
        _lastUsedUtc = DateTime.UtcNow;
        _idleTimer?.Dispose();
        if (IdleUnloadMinutes > 0 && _process is { HasExited: false })
        {
            int dueMs = Math.Clamp(IdleUnloadMinutes, 1, 120) * 60_000;
            _idleTimer = new System.Threading.Timer(_ => OnIdleTimeout(), null, dueMs, Timeout.Infinite);
        }
    }

    private void OnIdleTimeout()
    {
        if (_disposed) return;
        if (!_lifecycleLock.Wait(0)) return;
        try
        {
            if (_process is { HasExited: false })
            {
                var idle = DateTime.UtcNow - _lastUsedUtc;
                if (idle >= TimeSpan.FromMinutes(Math.Max(1, IdleUnloadMinutes) - 0.05))
                {
                    KillUnsafe($"アイドル解放 ({IdleUnloadMinutes}分経過)");
                }
            }
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    private void KillUnsafe(string reason)
    {
        _idleTimer?.Dispose();
        _idleTimer = null;

        if (_process != null)
        {
            try
            {
                if (!_process.HasExited)
                {
                    _process.Kill(entireProcessTree: true);
                    _process.WaitForExit(1500);
                }
            }
            catch { }
            try { _process.Dispose(); } catch { }
            _process = null;
            _port = 0;
            WorkerStateChanged?.Invoke(false, $"ローカルワーカー解放: {reason}");
        }
    }

    private static int GetFreeLoopbackPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _lifecycleLock.Wait();
        try { KillUnsafe("アプリ終了"); }
        finally { _lifecycleLock.Release(); }
        _healthClient.Dispose();
        _lifecycleLock.Dispose();
    }
}
