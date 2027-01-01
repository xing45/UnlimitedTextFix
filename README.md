# UnlimitedTextFix

> 解除游戏里输入框的字数上限：聊天、任务、起名……想打多长打多长。

[![Latest Release](https://img.shields.io/github/v/release/xing45/UnlimitedTextFix?display_name=tag&style=flat-square)](https://github.com/xing45/UnlimitedTextFix/releases/latest)
[![Downloads](https://img.shields.io/github/downloads/xing45/UnlimitedTextFix/total?style=flat-square)](https://github.com/xing45/UnlimitedTextFix/releases)

**[下载 UnlimitedTextFix.dll](https://github.com/xing45/UnlimitedTextFix/releases/latest/download/UnlimitedTextFix.dll)　·　[查看下载页](https://github.com/xing45/UnlimitedTextFix/releases/latest)**

![聊天框里打超长文字](docs/preview.jpg)

上图：聊天框里一直打字也不会被字数上限截断（红框），打完点右边的 ✓ 发送。

## 这是什么？

UnlimitedTextFix 是一个 gogh 的补丁模组：把游戏里各种输入框的「最大字数」解除掉 —— 聊天框、任务（MyMission）、起名等输入框都能继续打更多字。

它是一个**独立补丁**：不改 GoghUnlimitedText 的 dll，只负责解除输入框的长度限制。

安装很简单：装好 MelonLoader，把 `UnlimitedTextFix.dll` 丢进 `Mods`，再开启游戏。自动生效，没有快捷键。

> 目前是测试版。游戏官方改版后可能暂时不兼容。遇到异常，关掉游戏，把 `Mods\UnlimitedTextFix.dll` 删掉就会恢复原样。

## 功能

- **聊天框**：不再被字数上限截断，可以一直输入（打完点 ✓ 发送）。
- **任务（MyMission）输入框**：不再限制长度，也不会被自动截短。
- **其他输入框**：TMP_InputField、uGUI InputField、CommonInputField、CommonValidationInputField 的字数上限一并解除。
- 新出现的输入框也会自动解除（打开时处理）。
- 只改输入框的长度限制：不写存档、不碰别的 mod。

## 操作 / 设置

没有快捷键，装上就生效。

可选设置（`UserData\MelonPreferences.cfg` 的 `[UnlimitedTextFix]` 段）：

| 项 | 默认 | 说明 |
|---|---|---|
| `Enabled` | true | 总开关 |
| `ScanMode` | `on-demand` | `on-demand` = 按需处理新出现的输入框；`legacy` = 交回旧的定时扫描 |
| `VerboseLog` | false | 详细日志 |

## 安装方式

### 第 1 步：安装 MelonLoader

1. 打开 [MelonLoader Installer 官方下载页](https://github.com/LavaGang/MelonLoader.Installer/releases)。
2. 下载安装器并打开，选 gogh 的 `gogh.exe`。
3. 版本选 **MelonLoader 0.7.3**，点 **Install**。

### 第 2 步：启动一次游戏

从 Steam 开启 gogh，看到游戏主画面后关掉游戏。这一步会生成 `Mods` 文件夹。

### 第 3 步：放入 DLL

1. 到 [Releases](https://github.com/xing45/UnlimitedTextFix/releases/latest) 下载 `UnlimitedTextFix.dll`。
2. 放进 gogh 文件夹的 `Mods`。
3. 再开游戏，完成。

```text
gogh 文件夹\Mods\UnlimitedTextFix.dll
```

（没有其他依赖，不需要带别的文件。）

游戏文件夹位置：**Steam 收藏库 → 右键 gogh → 管理 → 浏览本机文件**。

## 下载

- [下载 UnlimitedTextFix.dll](https://github.com/xing45/UnlimitedTextFix/releases/latest/download/UnlimitedTextFix.dll)
- [查看下载页](https://github.com/xing45/UnlimitedTextFix/releases/latest)
- [MelonLoader Installer 官方下载](https://github.com/LavaGang/MelonLoader.Installer/releases)

## 确认成功

- `MelonLoader\Latest.log` 里能看到：

  ```text
  [UTF] v0.2.0 loaded
  [UTF] mode=on-demand patches=9/9 fallback=10s
  ```

- 进房间，在聊天框里一直打字不会到某个字数就打不进去。

## 已知问题

- 只解除输入框的字数上限；超长文字之后怎么保存 / 显示，还是按游戏原本的逻辑来。
- 游戏官方更新后，个别输入框可能解锁不到（日志里会有 `[UTF] patch fail ...`）。
- 目前是测试版，游戏官方更新后可能暂时不兼容。

## 常见问题

### 怎么确认生效了？

看 `MelonLoader\Latest.log` 里的 `[UTF] v0.2.0 loaded` / `patches=9/9`；然后去聊天框打一长串字试试。

### 和 GoghUnlimitedText 冲突吗？

不冲突。UnlimitedTextFix 不改它的 dll，只解除输入框的长度限制。

### 可以和其他模组一起用吗？

可以。它只处理输入框的长度上限。

## 移除

关掉游戏，删掉这个文件即可：

```text
Mods\UnlimitedTextFix.dll
```

## 作者

**XingMang**（星茫）

---

<details>
<summary>给开发者</summary>

- 构建：`dotnet build -c Release -p:GameDir="<gogh 安装目录>"`（net6.0；只引用 MelonLoader / 0Harmony / Il2CppInterop / 引擎程序集，不引用游戏程序集）
- 源码：`UnlimitedTextFixMod.cs`（单文件；Harmony 9 处补丁：TMP / uGUI / Common 输入框字数上限 + 聊天输入长度 + MyMission 长度检查 / 截短）
- `dist/UnlimitedTextFix.dll`：0.2.0 构建（25,600 B，sha256 `4D3A92EE1F15…`）

</details>
