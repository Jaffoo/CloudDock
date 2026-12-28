using System;
using System.IO;
using System.Runtime.Versioning;
using System.Threading;
using System.Threading.Tasks;
using WinFsp.Native;

namespace CloudDock.Core;

/// <summary>Mounts a WebDAV account as a real Windows drive letter through WinFsp.</summary>
[SupportedOSPlatform("windows")]
public sealed class WinFspMounter : IDavMounter
{
    public string BackendName => "WinFsp";

    public async Task<IDavMountHandle> MountAsync(WebDavDriveConfig drive, string cacheDirectory, CancellationToken cancellationToken)
    {
        char letter = ConfigStore.NormalizeLetter(drive.Letter)[0];
        if (IsDriveLetterInUse(letter))
            throw new CloudDockException($"盘符 {letter}: 已被占用，请在“修改”中换一个盘符。");

        Directory.CreateDirectory(cacheDirectory);

        var client = new WebDavClient(drive.Url, drive.Username, drive.Password);
        FileSystemHost? host = null;
        try
        {
            WebDavQuota quota;
            try
            {
                quota = await client.ProbeAndGetQuotaAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (WebDavException ex)
            {
                throw new CloudDockException(ex.Message, ex);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                throw new CloudDockException("无法连接到 WebDAV 服务器：" + ex.Message, ex);
            }

            var sizing = VolumeSizing.Resolve(drive, quota);
            string label = drive.Name.Length > 32 ? drive.Name[..32] : drive.Name;

            var fileSystem = new WebDavFileSystem(client, cacheDirectory, sizing.Total, sizing.Free, label);
            int status;
            try
            {
                status = await Task.Run(() =>
                {
                    var h = new FileSystemHost(fileSystem);
                    int mountStatus = h.Mount(letter + ":");
                    if (mountStatus < 0)
                    {
                        h.Dispose();
                        return mountStatus;
                    }
                    host = h;
                    return mountStatus;
                }, cancellationToken).ConfigureAwait(false);
            }
            catch (DllNotFoundException ex)
            {
                throw new CloudDockException("未检测到 WinFsp 运行库，请先完成首次启动的环境引导并安装 WinFsp。", ex);
            }
            catch (BadImageFormatException ex)
            {
                throw new CloudDockException("WinFsp 与当前进程架构不匹配，请安装对应架构的 WinFsp。", ex);
            }
            catch (TypeInitializationException ex)
            {
                throw new CloudDockException("WinFsp 驱动未正确安装或未启动，请重新安装 WinFsp 后重试。", ex);
            }

            if (status < 0 || host is null)
            {
                throw new CloudDockException($"WinFsp 挂载到 {letter}: 失败（NTSTATUS 0x{status:X8}）：{DescribeMountStatus(status)}");
            }

            var mountedHost = host;
            string driveName = letter + ":";
            string? bridgeTarget = null;
            bool bridged = false;
            if (WindowsDriveBridge.IsProcessElevated())
            {
                // Elevated mapping lives in the administrator's logon session. Add the same drive
                // mapping to the interactive standard-user session so Explorer can see the drive.
                bridgeTarget = WindowsDriveBridge.QueryDriveTarget(driveName);
                if (!string.IsNullOrEmpty(bridgeTarget))
                {
                    if (WindowsDriveBridge.TryMapInInteractiveSession(driveName, bridgeTarget, out string bridgeError))
                    {
                        bridged = true;
                        Log.Write($"Drive {driveName} bridged into the interactive user session (target {bridgeTarget}).");
                    }
                    else
                    {
                        Log.Write($"Drive {driveName} bridge into interactive session failed: {bridgeError}");
                    }
                }
                else
                {
                    Log.Write($"Drive {driveName} bridge skipped: cannot query DOS device target.");
                }
            }
            return new WinFspMountHandle(client, mountedHost, driveName, sizing.Total, sizing.Free, sizing.UsedKnown, sizing.Source, bridgeTarget, bridged);
        }
        catch
        {
            try { host?.Dispose(); } catch { }
            client.Dispose();
            throw;
        }
    }

    private static string DescribeMountStatus(int status) => unchecked((uint)status) switch
    {
        0xC0000022 => "系统拒绝访问。请确认 WinFsp 服务（WinFsp.Launcher）正在运行，且未被安全软件或沙箱拦截。当前账户权限受限时，可先完全退出 CloudDock，再右键 CloudDock.exe 选择“以管理员身份运行”后重试。",
        0xC0000035 => "盘符或挂载点已被占用。",
        0xC0000033 or 0xC0000034 => "盘符名称无效或不存在。",
        0xC000000D => "参数无效，可能是 WinFsp 版本与驱动程序不匹配，请重新安装 WinFsp。",
        0xC0000001 => "WinFsp 驱动未正确响应，请重启系统或重新安装 WinFsp。",
        _ => "请确认盘符未被占用、WinFsp 已正确安装且服务正在运行。",
    };

    public static bool IsDriveLetterInUse(char letter)
    {
        try
        {
            foreach (var d in DriveInfo.GetDrives())
            {
                string name = d.Name;
                if (name.Length > 0 && char.ToUpperInvariant(name[0]) == letter)
                    return true;
            }
        }
        catch
        {
            // fall through to directory probe
        }
        try
        {
            return Directory.Exists(letter + ":\\");
        }
        catch
        {
            return false;
        }
    }

    private sealed class WinFspMountHandle : IDavMountHandle
    {
        private readonly WebDavClient _client;
        private readonly FileSystemHost _host;
        private readonly string? _bridgeTarget;
        private int _unmounted;

        public string MountPoint { get; }
        public ulong TotalBytes { get; }
        public ulong FreeBytes { get; }
        public bool UsedKnown { get; }
        public MountSizeSource SizeSource { get; }
        public bool BridgedToInteractiveSession { get; }

        public WinFspMountHandle(WebDavClient client, FileSystemHost host, string mountPoint,
            ulong totalBytes, ulong freeBytes, bool usedKnown, MountSizeSource sizeSource,
            string? bridgeTarget = null, bool bridgedToInteractiveSession = false)
        {
            _client = client;
            _host = host;
            _bridgeTarget = bridgeTarget;
            MountPoint = mountPoint;
            TotalBytes = totalBytes;
            FreeBytes = freeBytes;
            UsedKnown = usedKnown;
            SizeSource = sizeSource;
            BridgedToInteractiveSession = bridgedToInteractiveSession;
        }

        public async Task UnmountAsync()
        {
            if (Interlocked.Exchange(ref _unmounted, 1) != 0) return;
            try
            {
                await Task.Run(() =>
                {
                    if (BridgedToInteractiveSession && !string.IsNullOrEmpty(_bridgeTarget))
                    {
                        if (!WindowsDriveBridge.TryUnmapInInteractiveSession(MountPoint, _bridgeTarget, out string bridgeError))
                            Log.Write($"Remove bridged drive mapping {MountPoint} failed: {bridgeError}");
                    }
                    _host.Dispose();
                }).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log.Write("WinFsp unmount error: " + ex.Message);
            }
            finally
            {
                _client.Dispose();
            }
        }
    }
}
