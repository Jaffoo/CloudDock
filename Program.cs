using System;
using AwAUI;
using AwAUI.Desktop;
using AwAUI.Platform;
using AppPaths = CloudDock.Core.AppPaths;
using AwAUI.Shadcn;
using AwAUI.UI;
using CloudDock.Core;

namespace CloudDock;

public static class Program
{
    public static int Main(string[] args)
    {
        // Hidden helper mode: defines/removes a drive mapping in the interactive user's logon session
        // on behalf of an elevated CloudDock instance. Must run before single-instance / UI startup.
        if (OperatingSystem.IsWindows() && WindowsDriveBridge.TryRunHelper(args, out int helperExitCode))
            return helperExitCode;

#if DEBUG
        // Debug-only QA seam: run a second instance beside a developer instance during UI testing.
        string? debugInstanceId = Environment.GetEnvironmentVariable("CLOUDDOCK_DEBUG_INSTANCE_ID");
        string instanceId = string.IsNullOrWhiteSpace(debugInstanceId) ? AppPaths.AppName : debugInstanceId.Trim();
#else
        string instanceId = AppPaths.AppName;
#endif
        return AwAppBuilder.Create()
            // 注册 shadcn/ui 样式并声明为应用主题（替换默认 Fluent）
            .UseShadcnTheme()
            // 收紧渲染缓存预算：CloudDock 界面以文字/卡片为主，不需要默认那么大的图像与图层缓存
            .UseRenderCacheOptions(options =>
            {
                options.MaxGpuResourceBytes = 24L * 1024 * 1024;   // GPU 图像 + 图层缓存合计上限
                options.MaxGpuImageCacheBytes = 8L * 1024 * 1024;  // 图像纹理缓存上限
                options.MaxGpuLayerCacheBytes = 8L * 1024 * 1024;  // 图层缓存上限
                options.MaxGlyphCacheBytes = 4L * 1024 * 1024;     // 字形缓存上限（默认 8 MB）
                options.MaxRasterImageCacheBytes = 8L * 1024 * 1024;
                options.MaxGradientRowCacheBytes = 2L * 1024 * 1024;
                options.RasterThreads = 2;                         // 界面简单，限制光栅化后台线程数
            })
#if DEBUG
            // DevTools 只进 Debug 构建；F12 拾取元素，Ctrl+Shift+I 开关面板
            .UseDevToolsPanel()
#endif
            .UseAppId(AppPaths.AppName)
            .UseShutdownMode(ShutdownMode.OnExplicitShutdown)
            // 单实例：再次启动时把参数转发给已运行实例并唤出主窗口（静默启动时也能唤出）
            .UseSingleInstance(instanceId, _ => AppController.Current?.ShowMainWindow())
            .Run<CloudDockApplication>(args);
    }
}

/// <summary>Composition root: configuration, controller, main window and tray.</summary>
public sealed class CloudDockApplication : Application
{
    private AppController? _controller;

    protected override Node? CreateMainView() => new MainPage();

    protected override void ConfigureMainWindow(WindowOptions options)
    {
        options.Title = "CloudDock — WebDAV 本地磁盘";
        options.Size = new Size(1180, 780);
        options.MinWidth = 960;
        options.MinHeight = 640;
        try { options.Icon = AppLogo.CreateWindowIcon(); }
        catch (Exception ex) { Log.Write("Load window icon failed: " + ex.Message); }
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (Lifetime is not DesktopApplicationLifetime desktop)
        {
            base.OnFrameworkInitializationCompleted();
            return;
        }

        var store = new ConfigStore();
        var document = store.LoadOrCreate();

        WindowOptions options = ApplyMainWindowDefaults(MainWindowOptions.Clone());
        ConfigureMainWindow(options);
        var window = new Window(options) { Content = CreateMainView() };

        _controller = new AppController(this, desktop, store, document, desktop.Args ?? []);
        _controller.AttachWindow(window);
        _controller.Start();
    }

    public override void OnExit(int exitCode)
    {
        _controller?.Dispose();
        _controller = null;
        base.OnExit(exitCode);
    }
}
