namespace OuLive.Render.Testing;

/// <summary>
/// 合成测试音源：生成几个"元音 + 一个 CV 音素"的 wav 与配套 oto.ini。
///
/// 存在意义：
///   1. 让 M0/M1 的延迟与等价性测试**不依赖任何真实音源**（真实音源授权敏感、不入库）；
///   2. 给 CI 一个确定性输入；
///   3. 频率响应足够"像人声"，让 CheapTrick/非周期性分析有意义（而不是对静音做分析）。
///
/// 生成的是脉冲串激励 + 三个共振峰谐振器（源-滤波器模型），并非真实人声，只用于工程验证。
/// </summary>
public static class SyntheticVoicebank {
    sealed record Vowel(string Name, double F1, double F2, double F3);

    static readonly Vowel[] Vowels = [
        new("a", 800, 1200, 2500),
        new("i", 300, 2300, 3000),
        new("u", 350, 800, 2400),
        new("e", 500, 1800, 2500),
        new("o", 500, 1000, 2400),
    ];

    /// <summary>
    /// 护栏标记文件：只有带这个标记的目录才被认为是"本工具生成的测试音源"。
    /// 加它的原因是真实事故——引擎自检曾把 `--voicebank` 指向用户自备音源，
    /// 于是合成样本被写进用户的音源目录（覆盖了 readme.txt 并新增了 6 个 wav）。
    /// </summary>
    const string MarkerFile = "oulive-synthetic.txt";

    /// <summary>
    /// 判断目录是否"看起来是真实音源"：有 character.yaml/character.txt/prefix.map，
    /// 或者子目录里有非空 oto.ini（多音高布局）。这类目录**一律拒绝写入**。
    /// </summary>
    public static bool LooksLikeRealVoicebank(string directory) {
        if (!Directory.Exists(directory)) return false;
        if (File.Exists(Path.Combine(directory, MarkerFile))) return false;   // 我们自己生成的
        foreach (var name in new[] { "character.yaml", "character.txt", "prefix.map" }) {
            if (File.Exists(Path.Combine(directory, name))) return true;
        }
        try {
            foreach (var sub in Directory.EnumerateDirectories(directory)) {
                string oto = Path.Combine(sub, "oto.ini");
                if (File.Exists(oto) && new FileInfo(oto).Length > 0) return true;
            }
        } catch {
            // 读不了就当作"不确定"，交给调用方
        }
        return false;
    }

    public static string Generate(string directory, int sampleRate = 44100) {
        // **护栏**：绝不在真实音源目录里写测试数据（见 MarkerFile 的注释）
        if (LooksLikeRealVoicebank(directory)) {
            throw new InvalidOperationException(
                $"拒绝写入：{directory} 看起来是真实音源（含 character.yaml / prefix.map / 子目录 oto.ini）。" +
                $"合成测试音源只会写进带 {MarkerFile} 标记或空目录里；请改用 --synthetic 指向测试目录。");
        }
        Directory.CreateDirectory(directory);
        // 幂等：已经生成过就直接复用。否则每次调用都会重写 wav，把落盘分析缓存的时间戳键打乱
        // （实测表现为"缓存永远不命中"）。
        string oto = Path.Combine(directory, "oto.ini");
        if (File.Exists(Path.Combine(directory, MarkerFile)) && File.Exists(oto)
            && Vowels.All(v => File.Exists(Path.Combine(directory, $"v_{v.Name}.wav")))
            && File.Exists(Path.Combine(directory, "cv_ka.wav"))) {
            return directory;
        }

        var lines = new List<string>();
        int durationMs = 450;

        foreach (var vowel in Vowels) {
            string file = $"v_{vowel.Name}.wav";
            var samples = RenderVowel(vowel, sampleRate, durationMs, consonantMs: 0);
            WavReader.WriteMono16(Path.Combine(directory, file), samples, sampleRate);
            // left, right(cutoff), preutterance, overlap, consonant
            lines.Add($"{file}=a,0,50,30,15,60");
        }

        // 一个 CV 音素：60 ms 噪声起音 + 元音
        {
            string file = "cv_ka.wav";
            var samples = RenderVowel(Vowels[0], sampleRate, durationMs, consonantMs: 60);
            WavReader.WriteMono16(Path.Combine(directory, file), samples, sampleRate);
            lines.Add($"{file}=ka,0,50,40,20,60");
        }

        File.WriteAllLines(Path.Combine(directory, "oto.ini"), lines, new System.Text.UTF8Encoding(false));
        // 只写"本工具生成"的说明文件，**不写 readme.txt**：真实音源里那个文件是作者的说明，
        // 早先覆盖过用户音源的 readme.txt（已记录在 docs/03-risk-register.md R-30）。
        File.WriteAllText(Path.Combine(directory, MarkerFile),
            "OuLive 合成测试音源（自动生成，不是真实人声）。\n" +
            "此标记表示本目录由 OuLive 的测试代码生成；删除本文件即可让生成器不再把它当作自己的目录。\n",
            new System.Text.UTF8Encoding(false));
        return directory;
    }

    static float[] RenderVowel(Vowel vowel, int sampleRate, int durationMs, double consonantMs) {
        int total = sampleRate * durationMs / 1000;
        int consonantSamples = (int)(sampleRate * consonantMs / 1000.0);
        const double f0 = 200.0;
        var raw = new float[total];

        // 脉冲串激励（带轻微抖动，避免完全周期导致非周期性分析退化）
        var rng = new Random(12345);
        double phase = 0;
        for (int i = 0; i < total; i++) {
            double jitter = 1.0 + (rng.NextDouble() - 0.5) * 0.01;
            phase += f0 * jitter / sampleRate;
            if (phase >= 1.0) {
                phase -= 1.0;
                raw[i] = 1.0f;
            } else {
                raw[i] = (float)(-0.05 * Math.Sin(2 * Math.PI * phase)); // 少量声门泄漏
            }
        }
        // 起音段（CV 的辅音）：用带通噪声替代脉冲串
        for (int i = 0; i < consonantSamples && i < total; i++) {
            double t = (double)i / Math.Max(1, consonantSamples);
            raw[i] = (float)((rng.NextDouble() * 2 - 1) * 0.6 * Math.Exp(-3 * t));
        }

        // 三个共振峰串联
        var y = raw;
        foreach (double freq in new[] { vowel.F1, vowel.F2, vowel.F3 }) {
            y = Resonate(y, sampleRate, freq, bandwidth: 90);
        }

        // 幅度包络：起音 25 ms、尾部 90 ms 衰减
        int attack = (int)(sampleRate * 0.025);
        int release = (int)(sampleRate * 0.09);
        for (int i = 0; i < total; i++) {
            double env = 1.0;
            if (i < attack) env *= (double)i / attack;
            int fromEnd = total - 1 - i;
            if (fromEnd < release) env *= (double)fromEnd / release;
            y[i] = (float)(y[i] * env);
        }

        // 归一化到 0.5 峰值，避免削顶影响分析
        double peak = 0;
        foreach (var s in y) peak = Math.Max(peak, Math.Abs(s));
        if (peak > 0) {
            float scale = (float)(0.5 / peak);
            for (int i = 0; i < total; i++) y[i] *= scale;
        }
        return y;
    }

    /// <summary>二阶谐振器（极点对），用于造共振峰。</summary>
    static float[] Resonate(float[] input, int sampleRate, double freq, double bandwidth) {
        double r = Math.Exp(-Math.PI * bandwidth / sampleRate);
        double theta = 2 * Math.PI * freq / sampleRate;
        double a1 = 2 * r * Math.Cos(theta);
        double a2 = -r * r;
        double b0 = 1 - r;
        var output = new float[input.Length];
        double y1 = 0, y2 = 0;
        for (int i = 0; i < input.Length; i++) {
            double yn = b0 * input[i] + a1 * y1 + a2 * y2;
            y2 = y1;
            y1 = yn;
            output[i] = (float)yn;
        }
        return output;
    }
}
