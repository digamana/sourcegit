# CLAUDE.md

## 溝通偏好

- 回答一律使用**繁體中文**（程式碼、識別字、commit message 維持英文）。
- 使用者以 vibe coding 方式開發：請主動完成修改，改完自行建置驗證，再簡短說明改了什麼。

## 專案概要

SourceGit：開源跨平台 Git GUI 客戶端，使用 C# / .NET 10 + Avalonia UI（MVVM）。
透過呼叫系統的 `git` 指令列實作所有 Git 操作（不是用 libgit2）。

## 開發環境（本機）

- OS：Ubuntu 26.04（x86_64）
- .NET SDK 10（apt 套件 `dotnet-sdk-10.0`），`global.json` 要求 10.0+
- IDE：VS Code + C# Dev Kit + Avalonia 擴充套件
- `depends/AvaloniaEdit` 是 git submodule；若建置出現找不到 `AvaloniaEdit.csproj`，執行：
  `git submodule update --init --recursive`

## 常用指令

```bash
dotnet build SourceGit.slnx                          # 建置（改完程式碼後必跑）
dotnet run --project src/SourceGit.csproj            # 執行程式
dotnet format --verify-no-changes src/SourceGit.csproj   # 格式檢查（CI 會跑）
dotnet format src/SourceGit.csproj                   # 自動修正格式
node build/scripts/localization-check.js             # 檢查翻譯缺漏（需 npm 套件 fs-extra、xml2js）
```

本專案沒有單元測試專案；驗證方式為建置成功 + `dotnet format` 通過，必要時實際執行程式確認。

## 程式架構（src/）

| 資料夾 | 用途 |
|---|---|
| `Commands/` | 每個類別包裝一個 git 子指令，繼承 `Command`，設定 `Args` 後呼叫 `ExecAsync()` / `ReadToEndAsync()` |
| `Models/` | 純資料模型（Branch、Commit、Change…） |
| `ViewModels/` | MVVM ViewModel，繼承 CommunityToolkit.Mvvm 的 `ObservableObject`；對話框類操作繼承 `Popup` |
| `Views/` | Avalonia 介面，`Xxx.axaml` + `Xxx.axaml.cs`，通常與 ViewModel 同名對應 |
| `Converters/` | Avalonia 綁定用的 value converter |
| `Native/` | 平台相關實作（`Windows.cs` / `MacOS.cs` / `Linux.cs`，由 `OS.cs` 分派） |
| `AI/` | AI 助理（OpenAI / Azure OpenAI）整合 |
| `Resources/` | 主題、樣式、圖示、字型、語法高亮、多國語系 |
| `App.*.cs` | 應用程式進入點與全域工具 |

`depends/AvaloniaEdit` 是文字編輯器元件（fork），一般不需修改。

## 慣例

- 縮排 4 空格，遵循 `.editorconfig`；namespace 與資料夾對應（`SourceGit.Commands` 等）。
- 預設使用 compiled bindings（`AvaloniaUseCompiledBindingsByDefault`），axaml 需設定 `x:DataType`。
- Release 建置使用 Native AOT + trimming：避免反射；JSON 序列化走 `App.JsonCodeGen.cs` 的 source generator。
- git 指令以非同步方式執行，函式庫內部使用 `.ConfigureAwait(false)`。
- **介面文字不可寫死**：
  - 字串定義在 `src/Resources/Locales/*.axaml`，key 格式 `Text.Xxx.Yyy`。
  - axaml 中用 `{DynamicResource Text.Xxx}`，C# 中用 `App.Text("Xxx", args...)`（省略 `Text.` 前綴）。
  - 新增 key 時至少加入 `en_US.axaml`；本機使用者用繁中，建議同時加入 `zh_TW.axaml`。
