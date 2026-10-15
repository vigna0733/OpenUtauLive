using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Loader;

namespace OuLive.OpenUtau;

/// <summary>
/// 让"引用已安装的 OpenUTAU"这件事在运行时真的能跑起来：
///   · 把 OpenUTAU 安装目录注册进程序集解析（OpenUtau.Core 的依赖：NumSharp / NAudio / SDL3 …）
///   · 给 OpenUtau.Core **和** 本程序集注册原生库解析（worldline.dll / onnxruntime.dll …）
///
/// 为什么需要它：我们的输出目录里只有自己的程序集，OpenUtau 的一百多个依赖仍在安装目录。
/// 与其把它们全拷贝过来（200 MB+），不如在运行时按需探测。
/// </summary>
public static class OpenUtauProbe {
    static bool _installed;
    static string? _directory;

    /// <summary>被解析到的 OpenUTAU 目录（找不到时为 null）。</summary>
    public static string? Directory => _directory;

    public static bool IsAvailable => _directory != null;

    public static void Install() {
        if (_installed) return;
        _installed = true;

        _directory = ResolveDirectory();
        if (_directory == null) return;

        AssemblyLoadContext.Default.Resolving += ResolveManaged;
        NativeLibrary.SetDllImportResolver(typeof(OpenUtauProbe).Assembly, ResolveNative);
    }

    public static string? ResolveDirectory() {
        foreach (var candidate in Candidates()) {
            if (string.IsNullOrWhiteSpace(candidate)) continue;
            string full = Path.GetFullPath(candidate);
            if (File.Exists(Path.Combine(full, "OpenUtau.Core.dll"))) return full;
        }
        return null;
    }

    static IEnumerable<string?> Candidates() {
        yield return Environment.GetEnvironmentVariable("OULIVE_OPENUTAU_DIR");
        var meta = typeof(OpenUtauProbe).Assembly
            .GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(a => a.Key == "OpenUtauDir")?.Value;
        yield return meta;
        if (OperatingSystem.IsWindows()) yield return @"D:\OpenUtau-win-x64";
        if (OperatingSystem.IsMacOS()) yield return "/Applications/OpenUtau.app/Contents/MacOS";
    }

    static Assembly? ResolveManaged(AssemblyLoadContext context, AssemblyName name) {
        if (_directory == null || string.IsNullOrEmpty(name.Name)) return null;
        string path = Path.Combine(_directory, name.Name + ".dll");
        if (File.Exists(path)) return context.LoadFromAssemblyPath(path);
        return null;
    }

    /// <summary>本程序集的原生解析：一律回落到 OpenUTAU 目录。</summary>
    static IntPtr ResolveNative(string libraryName, Assembly assembly, DllImportSearchPath? searchPath) {
        if (_directory == null) return IntPtr.Zero;
        foreach (var candidate in new[] { libraryName, libraryName + ".dll", "lib" + libraryName + ".so", "lib" + libraryName + ".dylib" }) {
            string path = Path.Combine(_directory, candidate);
            if (File.Exists(path) && NativeLibrary.TryLoad(path, out var handle)) return handle;
        }
        return IntPtr.Zero;
    }

    /// <summary>给已加载的 OpenUTAU 程序集也装上原生解析器（它自己 P/Invoke worldline / onnxruntime）。</summary>
    public static void InstallNativeResolverFor(Assembly assembly) {
        if (_directory == null) return;
        try {
            NativeLibrary.SetDllImportResolver(assembly, ResolveNative);
        } catch (InvalidOperationException) {
            // 同一程序集已经注册过解析器：忽略
        }
    }
}
