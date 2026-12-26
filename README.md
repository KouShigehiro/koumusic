# KouMusic 音乐播放器

基于 **.NET 10 / WPF** 的桌面音乐播放工具：本地曲库管理、歌词处理、音频标签识别、下载与音频格式转换（转换依赖内置 FFmpeg）。

## 解决方案结构

| 工程 | 说明 |
| --- | --- |
| `KouMusic` | WPF 桌面应用：模型、服务、下载管理、歌词与标签处理 |
| `KouMusic.Tests` | 单元测试 |

主要服务：音频标签、音频转换、下载管理、NCM 解码、歌词处理、设置持久化。

## 环境要求

- Windows 10 / 11（x64）
- .NET 10 SDK

## 构建与运行

```powershell
dotnet restore
dotnet build
dotnet run --project KouMusic
```

## 第三方组件

音频转换使用 FFmpeg（GPLv3），二进制随安装包分发，未纳入版本库；其许可证见 `Tools/ffmpeg-license.txt`。

## 许可

Copyright © 2026 Kou Shigehiro. 保留所有权利。
