using System.Reflection;
using System.Runtime.Loader;

namespace OuLive.OpenUtau;

public sealed record CoreCheck(string Name, bool Ok, string Detail);

/// <summary>
/// 对已安装 OpenUTAU 的**运行时自检**。存在意义（对应风险 R-20）：
/// 我们直接引用用户机器上的 OpenUtau.Core.dll，上游一改就可能失效 ——
/// 与其在渲染时炸掉，不如启动时用反射把关键类型/方法逐个点名，缺什么直接报出来。
/// </summary>
public static class CoreBridge {
    static Assembly? _core;

    public static string CoreVersion { get; private set; } = "(未加载)";
    public static string? CorePath { get; private set; }
    public static bool Loaded => _core != null;

    static readonly string[] RequiredTypes = [
        "Worldline", "ResamplerItem", "ClassicSinger", "ClassicSingerLoader",
        "VoicebankLoader", "Oto", "USinger", "RenderPhrase", "Phonemizer", "Frq", "Ustx",
    ];

    static readonly string[] RequiredWorldlineMethods = [
        "WorldAnalysisF0In", "WorldSynthesis", "WorldSynthesisSampleCount", "InitAnalysisConfig",
    ];

    public static bool EnsureLoaded(out string message) {
        OpenUtauProbe.Install();
        if (_core != null) {
            message = $"{CoreVersion} @ {CorePath}";
            return true;
        }
        var dir = OpenUtauProbe.Directory;
        if (dir == null) {
            message = "未找到 OpenUTAU 安装目录（请设置环境变量 OULIVE_OPENUTAU_DIR）";
            return false;
        }
        string path = Path.Combine(dir, "OpenUtau.Core.dll");
        try {
            _core = AssemblyLoadContext.Default.LoadFromAssemblyPath(path);
            OpenUtauProbe.InstallNativeResolverFor(_core);
            CorePath = path;
            CoreVersion = _core.GetName().Version?.ToString() ?? "?";
            message = $"{CoreVersion} @ {path}";
            return true;
        } catch (Exception e) {
            message = $"{e.GetType().Name}: {e.Message}";
            return false;
        }
    }

    public static IReadOnlyList<CoreCheck> SelfCheck() {
        var list = new List<CoreCheck>();
        if (_core == null) {
            list.Add(new CoreCheck("OpenUtau.Core", false, "未加载"));
            return list;
        }
        Type[] types;
        try {
            types = _core.GetExportedTypes();
        } catch (ReflectionTypeLoadException e) {
            types = e.Types.Where(t => t != null).Cast<Type>().ToArray();
        }
        var names = types.Select(t => t.Name).ToHashSet();
        foreach (var name in RequiredTypes) {
            bool ok = names.Contains(name);
            list.Add(new CoreCheck(name, ok, ok ? "存在" : "缺失（上游改动？见 docs/03-risk-register.md R-20）"));
        }
        var worldline = types.FirstOrDefault(t => t.Name == "Worldline");
        // 注意两点：
        //   1) WorldSynthesis 在上游有重载，GetMethod(name, flags) 会抛 AmbiguousMatchException；
        //   2) 这些 worldline 封装在上游大多是 internal（无访问修饰符），所以必须带 NonPublic。
        var methods = worldline?.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static) ?? [];
        foreach (var method in RequiredWorldlineMethods) {
            var found = methods.FirstOrDefault(m => m.Name == method);
            list.Add(new CoreCheck($"Worldline.{method}", found != null,
                found != null ? $"存在（{(found.IsPublic ? "public" : "internal")}）" : "缺失"));
        }
        return list;
    }

    /// <summary>
    /// 烟雾测试：通过 OpenUTAU 自己的封装调用原生 worldline.dll，返回值必须与我们的直连调用一致。
    /// 这一步同时验证了"程序集解析 + 原生库解析"两件事。
    /// </summary>
    public static bool SmokeTestNative(out string detail) {
        detail = "";
        if (_core == null) {
            detail = "OpenUtau.Core 未加载";
            return false;
        }
        Type? worldline;
        try {
            worldline = _core.GetExportedTypes().FirstOrDefault(t => t.Name == "Worldline");
        } catch (ReflectionTypeLoadException e) {
            worldline = e.Types.FirstOrDefault(t => t?.Name == "Worldline");
        }
        var method = worldline?.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
            .FirstOrDefault(m => m.Name == "WorldSynthesisSampleCount" && m.GetParameters().Length == 3);
        if (method == null) {
            detail = "找不到 Worldline.WorldSynthesisSampleCount(int,double,int)";
            return false;
        }
        object? viaCore = method.Invoke(null, [30, 10.0, 44100]);
        int direct = Render.Worldline.WorldSynthesisSampleCount(30, 10.0, 44100);
        detail = $"OpenUTAU 封装 = {viaCore}，直连 worldline = {direct}";
        return viaCore is int value && value == direct;
    }
}
