using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using AwAUI;
using AwAUI.Graphics;
using AwAUI.Platform;
using AppPaths = CloudDock.Core.AppPaths;
using AwAUI.UI;
using CloudDock.Core;

namespace CloudDock;

public sealed record OperationResult(bool Success, string Message, bool HasDetail = false, string? Detail = null);

/// <summary>
/// Application coordinator: owns config, mounts, tray, autostart and window lifetime.
/// UI components observe <see cref="Changed"/> and call the high-level operations here.
/// </summary>
public sealed class AppController : IDisposable
{
    private readonly Application _app;
    private readonly DesktopApplicationLifetime _lifetime;
    private readonly ConfigStore _store;
    private readonly object _docLock = new();

    private Window? _window;
    private TrayIcon? _tray;
    private bool _exiting;
    private bool _disposed;
    private bool _started;
    private CancellationTokenSource? _memoryTrimCts;
    private bool _memoryTrimPosted;

    public static AppController? Current { get; private set; }

    public ConfigDocument Document { get; }
    public MountService Mounts { get; }
    public bool SilentStart { get; }

    public string ConfigFilePath => _store.FilePath;
    public string DefaultCacheRoot => AppPaths.DefaultCacheRoot;
    public string CacheRoot => AppPaths.ResolveCacheRoot(Document.Config.CachePath);

    public bool TraySupported => _app.Platform.Tray.IsSupported;
    public bool TrayActive => _tray is not null;
    public bool AutoStartSupported => _app.Platform.AutoStart.IsSupported;
    public string BackendName => Mounts.Mounter.BackendName;

    /// <summary>Raised whenever config or mount state changes. May originate from a background thread.</summary>
    public event Action? Changed;

    public AppController(Application app, DesktopApplicationLifetime lifetime, ConfigStore store, ConfigDocument document, string[] args)
    {
        _app = app;
        _lifetime = lifetime;
        _store = store;
        Document = document;
        SilentStart = args.Any(a => string.Equals(a, "--silent", StringComparison.OrdinalIgnoreCase) ||
                                    string.Equals(a, "--minimized", StringComparison.OrdinalIgnoreCase));
        Mounts = new MountService(MounterFactory.CreateDefault());
        Mounts.Changed += RaiseChanged;
        HandleActivityMonitor.Idle += OnFileActivityIdle;
        RefreshCachePolicy();
        Current = this;
    }

    private void RefreshCachePolicy()
    {
        try { CacheLimiter.Configure(CacheRoot, GetDrives(), Document.Config.CacheLimitBytes); }
        catch (Exception ex) { Log.Write("RefreshCachePolicy failed: " + ex.Message); }
    }

    // ───────────────────────── Window / tray lifecycle ─────────────────────────

    public void AttachWindow(Window window)
    {
        _window = window;
        window.ClosingRequested += OnClosingRequested;
        window.Closed += OnWindowClosed;
        if (!SilentStart)
        {
            _lifetime.MainWindow = window;
        }
        else
        {
            // Silent start: stay alive without showing any window until the tray / second instance asks for it.
            _lifetime.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            _lifetime.MainWindow = null;
        }
    }

    public void Start()
    {
        if (_started) return;
        _started = true;
        _lifetime.ShutdownMode = ShutdownMode.OnExplicitShutdown;
        ApplyTray();
        _ = SyncAutoStartStateAsync();
        _ = AutoMountPreviousDrivesAsync();
        // Trim existing cache content to the configured limit in the background.
        _ = Task.Run(() =>
        {
            try { CacheLimiter.EnforceNow(); }
            catch (Exception ex) { Log.Write("Initial cache limit enforcement failed: " + ex.Message); }
        });
        // Silent/tray launch: no window is visible, so return render caches and idle pages to the OS.
        if (SilentStart) ScheduleMemoryTrim(TimeSpan.FromSeconds(10));
    }

    private void OnClosingRequested(WindowClosingEventArgs e)
    {
        if (_exiting || e.Reason == WindowCloseReason.ApplicationShutdown)
            return;

        // The tray icon and mounts are independent: hiding the window never unmounts anything.
        // - Tray enabled: closing the window hides it to the tray.
        // - Tray disabled but drives are (or are becoming) mounted: keep running silently in the
        //   background so mounted drives stay usable; relaunch CloudDock to show the window again.
        bool trayActive = _tray is not null;
        bool keepRunning = trayActive || Mounts.HasActiveMounts();
        if (keepRunning && _window is not null)
        {
            e.Cancel = true;
            _window.Hide();
            ScheduleMemoryTrim(TimeSpan.FromSeconds(6));
        }
    }

    private void OnWindowClosed(Window window)
    {
        if (_exiting) return;
        _ = ExitCoreAsync();
    }

    public void ShowMainWindow()
    {
        void Show()
        {
            if (_window is null || _exiting) return;
            CancelMemoryTrim();
            try
            {
                if (!ReferenceEquals(_lifetime.MainWindow, _window))
                    _lifetime.MainWindow = _window;
                if (!_window.IsShown)
                    _window.Show();
                _window.BringToFront();
                _window.Activate();
            }
            catch (Exception ex)
            {
                Log.Write("ShowMainWindow failed: " + ex.Message);
            }
        }

        var dispatcher = _lifetime.PlatformBackend?.Dispatcher;
        if (dispatcher is not null) dispatcher.Post(Show);
        else Show();
    }

    /// <summary>Tray menu "退出" / explicit quit: unmount everything and stop the message loop.</summary>
    public void ExitApplication()
    {
        var dispatcher = _lifetime.PlatformBackend?.Dispatcher;
        if (dispatcher is not null) dispatcher.Post(() => _ = ExitCoreAsync());
        else _ = ExitCoreAsync();
    }

    private async Task ExitCoreAsync()
    {
        if (_exiting) return;
        _exiting = true;
        CancelMemoryTrim();
        try
        {
            await Mounts.ShutdownAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            Log.Write("Exit unmount error: " + ex.Message);
        }
        DisposeTray();
        try { _lifetime.Shutdown(0); } catch (Exception ex) { Log.Write("Shutdown error: " + ex.Message); }
    }

    private void ApplyTray()
    {
        bool wanted = Document.Config.TrayEnabled && _app.Platform.Tray.IsSupported;
        if (wanted && _tray is null)
            CreateTray();
        else if (!wanted && _tray is not null)
            DisposeTray();
    }

    private void CreateTray()
    {
        try
        {
            var tray = _app.Platform.Tray.Create();
            tray.ToolTip = "CloudDock — WebDAV 磁盘";
            tray.Icon = AppLogo.CreateTrayIcon();
            var menu = new NativeMenu();
            menu.Items.Add(new NativeMenuItem("显示主窗口", ShowMainWindow));
            menu.Items.Add(NativeMenuItem.Separator());
            menu.Items.Add(new NativeMenuItem("退出 CloudDock", ExitApplication));
            tray.Menu = menu;
            tray.ClickBehavior = TrayIconClickBehavior.ClickOpensActionRightClickOpensMenu;
            tray.Clicked += ShowMainWindow;
            tray.IsVisible = true;
            _tray = tray;
        }
        catch (Exception ex)
        {
            Log.Write("Create tray failed: " + ex.Message);
            _tray = null;
        }
    }

    private void DisposeTray()
    {
        var tray = _tray;
        _tray = null;
        if (tray is null) return;
        try
        {
            tray.IsVisible = false;
            tray.Dispose();
        }
        catch (Exception ex)
        {
            Log.Write("Dispose tray failed: " + ex.Message);
        }
    }

    // ───────────────────────── Auto-start ─────────────────────────

    private AutoStartOptions BuildAutoStartOptions()
    {
        string exe = Environment.ProcessPath ?? string.Empty;
        string entry = Assembly.GetEntryAssembly()?.Location ?? string.Empty;
        var args = new List<string>();
        if (Path.GetFileNameWithoutExtension(exe).Equals("dotnet", StringComparison.OrdinalIgnoreCase) &&
            entry.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
        {
            args.Add(entry);
        }
        args.Add("--silent");
        return new AutoStartOptions
        {
            DisplayName = "CloudDock",
            ExecutablePath = exe,
            Arguments = args,
        };
    }

    private async Task SyncAutoStartStateAsync()
    {
        if (!_app.Platform.AutoStart.IsSupported) return;
        try
        {
            bool actual = await _app.Platform.AutoStart.IsEnabledAsync().ConfigureAwait(true);
            if (actual != Document.Config.AutoStart)
            {
                Document.Config = Document.Config with { AutoStart = actual };
                _store.Save(Document);
                RaiseChanged();
            }
        }
        catch (Exception ex)
        {
            Log.Write("AutoStart check failed: " + ex.Message);
        }
    }

    /// <summary>
    /// Startup restore: every time CloudDock starts (silent auto-start, manual launch, or any other
    /// launch), re-mount every drive that was still mounted when CloudDock last ran. Mount flags are
    /// intentionally NOT cleared when the application exits — only an explicit "卸载" clears them.
    /// </summary>
    private async Task AutoMountPreviousDrivesAsync()
    {
        List<string> ids;
        lock (_docLock)
            ids = Document.Webdav.Where(d => d.Mounted).Select(d => d.Id).ToList();
        if (ids.Count == 0) return;

        try
        {
            // Give the shell / network providers a brief moment to settle after startup.
            await Task.Delay(TimeSpan.FromMilliseconds(1200)).ConfigureAwait(true);
            for (int i = 0; i < ids.Count; i++)
            {
                if (_exiting) return;
                string id = ids[i];
                for (int attempt = 0; attempt < 3 && !_exiting; attempt++)
                {
                    var drive = FindDrive(id);
                    if (drive is null || !drive.Mounted) break; // removed or explicitly unmounted meanwhile
                    var current = Mounts.GetSnapshot(id);
                    if (current.IsMounted || current.IsBusy) break;

                    string cacheDir = CacheDirectoryFor(drive);
                    var result = await Mounts.MountAsync(drive, cacheDir).ConfigureAwait(true);
                    if (result.Phase == MountPhase.Mounted)
                    {
                        Log.Write($"Auto-mounted '{drive.Name}' at {result.MountPoint} on startup.");
                        break;
                    }
                    Log.Write($"Auto-mount '{drive.Name}' attempt {attempt + 1} failed: {result.Error}");
                    if (attempt < 2)
                        await Task.Delay(TimeSpan.FromSeconds(3)).ConfigureAwait(true);
                }
            }
        }
        catch (Exception ex)
        {
            Log.Write("Auto-mount startup sequence error: " + ex.Message);
        }
        finally
        {
            RaiseChanged();
            if (SilentStart) ScheduleMemoryTrim(TimeSpan.FromSeconds(6));
        }
    }

    // ───────────────────────── Config helpers ─────────────────────────

    public WebDavDriveConfig? FindDrive(string id)
    {
        lock (_docLock) return Document.Webdav.FirstOrDefault(d => d.Id == id);
    }

    public IReadOnlyList<WebDavDriveConfig> GetDrives()
    {
        lock (_docLock) return Document.Webdav.ToList();
    }

    public AppConfig GetConfigSnapshot()
    {
        lock (_docLock) return Document.Config with { };
    }

    public string CacheDirectoryFor(WebDavDriveConfig drive) => CacheService.DriveCacheDirectory(Document, drive);

    public long GetTotalCacheSize()
    {
        long total = 0;
        foreach (var d in GetDrives())
            total += CacheService.GetDriveCacheSize(Document, d);
        return total;
    }

    // ───────────────────────── Drive CRUD ─────────────────────────

    public OperationResult SaveDrive(WebDavDriveConfig drive, bool isNew)
    {
        string name = (drive.Name ?? string.Empty).Trim();
        string url = (drive.Url ?? string.Empty).Trim();
        if (name.Length == 0) return new OperationResult(false, "请填写盘名称。");
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            return new OperationResult(false, "WebDAV 地址必须是有效的 http:// 或 https:// 地址。");

        drive.Name = name;
        drive.Url = url;
        drive.Letter = ConfigStore.NormalizeLetter(drive.Letter);
        drive.Username = (drive.Username ?? string.Empty).Trim();
        drive.Password ??= string.Empty;
        if (drive.SizeBytes is <= 0) drive.SizeBytes = null;
        if (isNew) drive.Id = Guid.NewGuid().ToString("N");

        string? oldCacheDir = null;
        string? newCacheDir = null;
        lock (_docLock)
        {
            var others = Document.Webdav.Where(d => d.Id != drive.Id).ToList();
            if (others.Any(d => string.Equals(d.Name, drive.Name, StringComparison.OrdinalIgnoreCase)))
                return new OperationResult(false, $"盘名称“{drive.Name}”已存在，请换一个名称。");
            if (others.Any(d => string.Equals(d.Letter, drive.Letter, StringComparison.OrdinalIgnoreCase)))
                return new OperationResult(false, $"盘符 {drive.Letter}: 已被另一个磁盘使用，请换一个盘符。");

            if (isNew)
            {
                drive.Mounted = false; // a freshly saved drive is never auto-mounted
                Document.Webdav = [.. Document.Webdav, drive];
            }
            else
            {
                int index = Document.Webdav.FindIndex(d => d.Id == drive.Id);
                if (index < 0) return new OperationResult(false, "要修改的磁盘不存在（可能已被删除）。");
                var previous = Document.Webdav[index];
                // Editing never changes the persisted "was mounted" intent.
                drive.Mounted = previous.Mounted;
                if (!string.Equals(previous.Name, drive.Name, StringComparison.Ordinal))
                {
                    // The cache folder is named after the drive; drop the old folder after a rename.
                    oldCacheDir = CacheService.DriveCacheDirectory(Document, previous);
                    newCacheDir = AppPaths.DriveCacheDirectory(CacheRoot, drive.Name, drive.Id);
                }
                Document.Webdav = [.. Document.Webdav.Take(index), drive, .. Document.Webdav.Skip(index + 1)];
            }
            try
            {
                _store.Save(Document);
            }
            catch (Exception ex)
            {
                return new OperationResult(false, "保存配置失败：" + ex.Message);
            }
        }
        if (oldCacheDir is not null && newCacheDir is not null &&
            !string.Equals(oldCacheDir, newCacheDir, StringComparison.OrdinalIgnoreCase))
        {
            CacheService.ClearDirectory(oldCacheDir);
        }
        RaiseChanged();
        return new OperationResult(true, isNew ? "磁盘已保存，可在列表中手动点击“挂载”。" : "磁盘配置已更新。");
    }

    public async Task<OperationResult> DeleteDriveAsync(string id)
    {
        var drive = FindDrive(id);
        if (drive is null) return new OperationResult(false, "磁盘不存在。");
        var snap = Mounts.GetSnapshot(id);
        if (snap.Phase is MountPhase.Mounting or MountPhase.Unmounting)
            return new OperationResult(false, "当前有挂载操作正在进行，请稍后再试。");

        string cacheDir = CacheDirectoryFor(drive);
        if (snap.Phase == MountPhase.Mounted)
            await Mounts.UnmountAsync(id).ConfigureAwait(true);

        lock (_docLock)
        {
            Document.Webdav = Document.Webdav.Where(d => d.Id != id).ToList();
            try { _store.Save(Document); }
            catch (Exception ex) { return new OperationResult(false, "保存配置失败：" + ex.Message); }
        }

        var cleared = CacheService.ClearDirectory(cacheDir);
        RaiseChanged();
        string msg = $"已删除“{drive.Name}”并清空缓存（释放 {Format.Bytes(cleared.FreedBytes)}）。";
        if (!cleared.Success) msg += " 注意：" + cleared.Message;
        return new OperationResult(true, msg, true, cleared.Success ? null : cleared.Message);
    }

    public OperationResult ClearDriveCache(string id)
    {
        var drive = FindDrive(id);
        if (drive is null) return new OperationResult(false, "磁盘不存在。");
        var snap = Mounts.GetSnapshot(id);
        if (snap.Phase is MountPhase.Mounting or MountPhase.Mounted or MountPhase.Unmounting)
            return new OperationResult(false, "该盘当前处于挂载状态，请先卸载后再清空缓存。");

        string cacheDir = CacheDirectoryFor(drive);
        var cleared = CacheService.ClearDirectory(cacheDir);
        RaiseChanged();
        if (!cleared.Success) return new OperationResult(false, cleared.Message);
        return new OperationResult(true, $"已清空“{drive.Name}”的缓存，释放 {Format.Bytes(cleared.FreedBytes)}。");
    }

    public OperationResult ClearAllCaches()
    {
        var drives = GetDrives();
        if (drives.Count == 0) return new OperationResult(false, "还没有配置任何磁盘。");
        var skipped = new List<string>();
        int clearedCount = 0;
        long freed = 0;
        var failures = new List<string>();
        foreach (var d in drives)
        {
            var snap = Mounts.GetSnapshot(d.Id);
            if (snap.Phase is MountPhase.Mounting or MountPhase.Mounted or MountPhase.Unmounting)
            {
                skipped.Add(d.Name);
                continue;
            }
            var r = CacheService.ClearDirectory(CacheDirectoryFor(d));
            if (r.Success) { clearedCount++; freed += r.FreedBytes; }
            else failures.Add(d.Name);
        }
        RaiseChanged();
        if (clearedCount == 0 && failures.Count == 0)
            return new OperationResult(false, "所有磁盘都处于挂载状态，请先卸载后再清空缓存。");
        string msg = $"已清空 {clearedCount} 个磁盘的缓存，共释放 {Format.Bytes(freed)}。";
        if (skipped.Count > 0) msg += $" 已跳过挂载中的磁盘：{string.Join("、", skipped)}。";
        if (failures.Count > 0) msg += $" 部分磁盘清理失败：{string.Join("、", failures)}。";
        return new OperationResult(failures.Count == 0, msg);
    }

    // ───────────────────────── Mount operations ─────────────────────────

    public async Task<MountSnapshot> MountDriveAsync(string id)
    {
        var drive = FindDrive(id);
        if (drive is null)
            return new MountSnapshot(id, MountPhase.Failed, null, 0, 0, false, MountSizeSource.Default1T, "磁盘配置不存在。");
        string cacheDir = CacheDirectoryFor(drive);
        var result = await Mounts.MountAsync(drive, cacheDir).ConfigureAwait(true);
        if (result.Phase == MountPhase.Mounted)
            PersistMountFlag(id, true);
        return result;
    }

    public async Task<MountSnapshot> UnmountDriveAsync(string id)
    {
        var result = await Mounts.UnmountAsync(id).ConfigureAwait(true);
        // Only an explicit unmount clears the persisted mount state; exits keep it for logon restore.
        if (result.Phase == MountPhase.Unmounted)
            PersistMountFlag(id, false);
        return result;
    }

    /// <summary>Updates config.json → webdav[i].mounted without touching mount state in memory.</summary>
    private void PersistMountFlag(string id, bool mounted)
    {
        bool changed = false;
        lock (_docLock)
        {
            int index = Document.Webdav.FindIndex(d => d.Id == id);
            if (index >= 0 && Document.Webdav[index].Mounted != mounted)
            {
                var updated = Document.Webdav[index] with { Mounted = mounted };
                Document.Webdav = [.. Document.Webdav.Take(index), updated, .. Document.Webdav.Skip(index + 1)];
                changed = true;
                try { _store.Save(Document); }
                catch (Exception ex) { Log.Write("Persist mount flag failed: " + ex.Message); }
            }
        }
        if (changed) RaiseChanged();
    }

    public bool HasActiveMounts() => Mounts.HasActiveMounts();

    // ───────────────────────── Settings ─────────────────────────

    public async Task<OperationResult> SaveSettingsAsync(string cachePath, bool autoStart, bool trayEnabled, long cacheLimitBytes)
    {
        if (cacheLimitBytes <= 0)
            cacheLimitBytes = AppConfig.DefaultCacheLimitBytes;
        string raw = (cachePath ?? string.Empty).Trim();
        if (raw.Length > 0)
        {
            string full;
            try { full = Path.GetFullPath(raw); }
            catch (Exception ex) { return new OperationResult(false, "缓存路径无效：" + ex.Message); }
            if (!Path.IsPathRooted(full))
                return new OperationResult(false, "缓存路径必须是绝对路径，或留空使用默认路径。");
            try
            {
                Directory.CreateDirectory(full);
                string probe = Path.Combine(full, ".clouddock-write-test-" + Guid.NewGuid().ToString("N"));
                File.WriteAllText(probe, "ok");
                File.Delete(probe);
            }
            catch (Exception ex)
            {
                return new OperationResult(false, "缓存路径不可写：" + ex.Message);
            }
            raw = full;
        }

        // Ensure no two drives would share the same cache directory after the change.
        string newRoot = AppPaths.ResolveCacheRoot(raw);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var d in GetDrives())
        {
            string dir = AppPaths.DriveCacheDirectory(newRoot, d.Name, d.Id);
            if (!seen.Add(dir))
                return new OperationResult(false, "该缓存路径会导致多个磁盘共用同一缓存目录，请换一个路径。");
        }

        bool oldAutoStart = Document.Config.AutoStart;
        if (autoStart != oldAutoStart || autoStart)
        {
            if (!_app.Platform.AutoStart.IsSupported)
            {
                if (autoStart) return new OperationResult(false, "当前平台不支持开机自启动。");
            }
            else
            {
                try
                {
                    bool ok = await _app.Platform.AutoStart.SetEnabledAsync(autoStart, BuildAutoStartOptions()).ConfigureAwait(true);
                    if (!ok && autoStart != oldAutoStart)
                        return new OperationResult(false, "写入开机自启动项失败，请检查系统权限或安全软件拦截。");
                }
                catch (Exception ex)
                {
                    return new OperationResult(false, "设置开机自启动失败：" + ex.Message);
                }
            }
        }

        try
        {
            lock (_docLock)
            {
                Document.Config = new AppConfig { CachePath = raw, CacheLimitBytes = cacheLimitBytes, AutoStart = autoStart, TrayEnabled = trayEnabled };
                _store.Save(Document);
            }
        }
        catch (Exception ex)
        {
            return new OperationResult(false, "保存配置失败：" + ex.Message);
        }

        ApplyTray();
        RaiseChanged();
        // Apply a possibly smaller cache limit right away.
        try { await Task.Run(() => CacheLimiter.EnforceNow()).ConfigureAwait(true); }
        catch (Exception ex) { Log.Write("Cache limit enforcement after settings save failed: " + ex.Message); }
        return new OperationResult(true, "设置已保存。");
    }

    // ───────────────────────── Prerequisite (WinFsp / davfs2) ─────────────────────────

    public PrerequisiteInfo CheckPrerequisite() => PrerequisiteService.Check();

    public Task<(bool Success, string Output)> InstallPrerequisiteAsync(CancellationToken ct = default) =>
        PrerequisiteService.InstallAsync(ct);

    // ───────────────────────── Events / dispose ─────────────────────────

    private void RaiseChanged()
    {
        RefreshCachePolicy();
        try { Changed?.Invoke(); }
        catch (Exception ex) { Log.Write("Controller.Changed handler error: " + ex.Message); }
    }

    // ───────────────────────── Idle memory reclamation ─────────────────────────

    /// <summary>
    /// Schedules an aggressive memory trim for when the window is hidden (tray / background) or when a
    /// silent auto-start instance has finished its startup work. Cancelled as soon as the window is shown.
    /// </summary>
    private void ScheduleMemoryTrim(TimeSpan delay)
    {
        var cts = new CancellationTokenSource();
        var previous = Interlocked.Exchange(ref _memoryTrimCts, cts);
        if (previous is not null)
        {
            try { previous.Cancel(); previous.Dispose(); } catch { }
        }
        _ = Task.Run(async () =>
        {
            try { await Task.Delay(delay, cts.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
            if (cts.IsCancellationRequested || _exiting) return;
            var dispatcher = _lifetime.PlatformBackend?.Dispatcher;
            if (dispatcher is null) return;
            if (Interlocked.Exchange(ref _memoryTrimPosted, true)) return;
            dispatcher.Post(() =>
            {
                Interlocked.Exchange(ref _memoryTrimPosted, false);
                TrimProcessMemoryOnUiThread();
            });
        });
    }

    private void CancelMemoryTrim()
    {
        var cts = Interlocked.Exchange(ref _memoryTrimCts, null);
        if (cts is null) return;
        try { cts.Cancel(); cts.Dispose(); } catch { }
    }

    /// <summary>
    /// Raised on a worker thread a few seconds after a burst of mounted file handles has been closed.
    /// Reclaims managed garbage + working set created while reading/writing files, even if the window
    /// stays open, and gently trims renderer caches on the UI thread.
    /// </summary>
    private void OnFileActivityIdle()
    {
        if (_exiting || _disposed) return;
        try
        {
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
        }
        catch (Exception ex)
        {
            Log.Write("File-idle GC failed: " + ex.Message);
        }
        if (OperatingSystem.IsWindows())
        {
            try { NativeProcessMemory.TrimWorkingSet(); }
            catch (Exception ex) { Log.Write("File-idle working set trim failed: " + ex.Message); }
        }
        var dispatcher = _lifetime.PlatformBackend?.Dispatcher;
        if (dispatcher is null) return;
        dispatcher.Post(() =>
        {
            if (_exiting || _window is null || !_window.IsVisible) return;
            try { _window.Host?.TrimMemory(aggressive: false); }
            catch (Exception ex) { Log.Write("File-idle soft TrimMemory failed: " + ex.Message); }
        });
    }

    private void TrimProcessMemoryOnUiThread()
    {
        if (_exiting || _window is null) return;
        // Only trim while nothing is visible; trimming an active window would cause visible page faults.
        if (_window.IsVisible) return;
        try { _window.Host?.TrimMemory(aggressive: true); }
        catch (Exception ex) { Log.Write("Renderer TrimMemory failed: " + ex.Message); }
        try
        {
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
        }
        catch (Exception ex)
        {
            Log.Write("Idle GC failed: " + ex.Message);
        }
        if (OperatingSystem.IsWindows())
        {
            try { NativeProcessMemory.TrimWorkingSet(); }
            catch (Exception ex) { Log.Write("Working set trim failed: " + ex.Message); }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _exiting = true;
        HandleActivityMonitor.Idle -= OnFileActivityIdle;
        CancelMemoryTrim();
        DisposeTray();
        try { Mounts.ShutdownAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult(); } catch { }
        if (ReferenceEquals(Current, this)) Current = null;
    }
}


/// <summary>Windows-only: asks the OS to trim this process's working set after idle/background cleanup.</summary>
internal static class NativeProcessMemory
{
    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetProcessWorkingSetSize(IntPtr hProcess, IntPtr dwMinimumWorkingSetSize, IntPtr dwMaximumWorkingSetSize);

    public static void TrimWorkingSet()
    {
        if (!OperatingSystem.IsWindows()) return;
        // (SIZE_T)-1, (SIZE_T)-1 removes as many pages as possible from the working set.
        SetProcessWorkingSetSize(GetCurrentProcess(), new IntPtr(-1), new IntPtr(-1));
    }
}

/// <summary>Human-readable formatting helpers shared by the UI.</summary>
public static class Format
{
    public static string Bytes(ulong bytes)
    {
        if (bytes == 0) return "0 B";
        string[] units = ["B", "KB", "MB", "GB", "TB", "PB"];
        double value = bytes;
        int unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }
        return unit == 0 ? $"{bytes} B" : $"{value:0.##} {units[unit]}";
    }

    public static string Bytes(long bytes) => bytes <= 0 ? "0 B" : Bytes((ulong)bytes);

    public static string SizeSourceLabel(MountSizeSource source) => source switch
    {
        MountSizeSource.Manual => "手动设置容量",
        MountSizeSource.WebDavQuota => "WebDAV 实际容量",
        _ => "默认 1 TB（服务器未返回容量）",
    };
}
