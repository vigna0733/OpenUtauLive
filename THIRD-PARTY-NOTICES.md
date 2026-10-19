# Third-Party Notices

本仓库自身的代码以 **MPL-2.0** 授权（见 `LICENSE`）。以下为随本项目一起分发或运行时引用的第三方软件逐条声明。**本项目不分发任何 UTAU 音源**。

## 1. OpenUTAU（含 worldline.dll / OpenUtau.Core.dll）

- 来源：<https://github.com/stakira/OpenUtau>
- 许可证：**MIT License**

> The MIT License (MIT)
> Copyright (c) 2014 StAkira
>
> Permission is hereby granted, free of charge, to any person obtaining a copy of this software and associated documentation files (the "Software"), to deal in the Software without restriction, including without limitation the rights to use, copy, modify, merge, publish, distribute, sublicense, and/or sell copies of the Software, and to permit persons to whom the Software is furnished to do so, subject to the following conditions:
>
> The above copyright notice and this permission notice shall be included in all copies or substantial portions of the Software.
>
> THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY, FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM, OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE SOFTWARE.

使用方式：
- **worldline.dll**——作为**未修改二进制**经 P/Invoke 用于音源分析（worldline 引擎；其内含的 WORLD 库同为 MIT，作者 M. Morise）。
- **OpenUtau.Core.dll**——**运行时从用户本机已安装的 OpenUTAU 程序集解析引用，不随本项目分发**；音源/oto 加载与经典合成链回退（`OULIVE_SYNTHK=classic`，逐位对齐 OpenUTAU 参考输出）依赖其行为。

## 2. CLAP（CLertain Audio Plugin）

- 来源：<https://github.com/free-audio/clap>
- 许可证：**MIT License**（本仓库经 FetchContent 固定 tag `1.2.2`/`1.2.6` 头侧车）
- 完整许可文本随依赖分发的 `LICENSE` 文件提供；版权：CLAP authors（MIT）。

## 3. clap-wrapper

- 来源：<https://github.com/free-audio/clap-wrapper>
- 许可证：**MIT License**（本仓库固定 tag `v0.16.0`，commit `1cca996e96f29ab2be7ae9f8cfe532bbc92e1dd6`，tarball SHA256 见 `docs/04` V129；首次取用时的核验记录同处）
- 用途：将同一 CLAP 插件核包装为 VST3 发行态（thin 形态）。

## 4. Steinberg VST3 SDK

- 来源：<https://github.com/steinbergmedia/vst3sdk>
- 许可证：**MIT License**（本仓库固定 tag `v3.8.0_build_66`；四个子模块 base/cmake/pluginterfaces/public.sdk 同 tag 指针装配）
- `Copyright (c) 2025, Steinberg Media Technologies GmbH`，MIT 文本同上式样，完整原文随 SDK 分发文件提供。

## 5. .NET / MSVC 运行时

- 引擎依赖 .NET 10 运行时（MIT，随 .NET 安装的许可文书为准）；插件/引擎二进制链接 Microsoft Visual C++ 运行时（其再分发条款以 Microsoft 相应许可文书为准）。

## 6. 明确排除

- **任何 UTAU 音源、歌声素材、插图与语音**——均由最终用户自行安装，本项目不打包、不分发、不背书任何音源内容；音源使用授权由音源各自的条款约束。
- 第三方 resampler（moresampler / fresamp / wavtool 系列、macres / RUCE 等）——不捆绑（其中 macres/RUCE 为 GPL-3.0，本项目无衍生）。

---

**MIT 合规要点**（本项目履行方式）：以上 MIT 组件再分发时保留版权与许可声明（本文件即载体）；本仓库代码以 MPL-2.0 附 Exhibit A 声明（见 `LICENSE`）。OpenUTAU/MIT 与 MPL-2.0 兼容（MIT 代码可并入 MPL 更大作品而不改变其原许可）。
