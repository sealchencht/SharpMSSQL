# SharpMSSQL — Claude Code 工作手冊

## 專案定位

OSEP PEN-300 **Module 17 (MS SQL in Active Directory)** 的全攻擊技術,整合成
**單一 C# CLI**,管線 (pipeline) 架構。授權使用情境:**OSEP 官方實驗室 /
自有授權測試環境 / 經授權紅隊演練**。所有新增功能預設按此脈絡設計。

## 開發環境

- **Target**:.NET Framework 4.5.2 (`SharpMSSQL\SharpMSSQL.csproj`)
- **Build**:`msbuild SharpMSSQL.sln /p:Configuration=Release`
  - MSBuild 路徑:`C:\Program Files\Microsoft Visual Studio\2022\Professional\MSBuild\Current\Bin\MSBuild.exe`
  - csc.exe:`C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe`
- **OS**:Windows 11 / PowerShell 為主,也支援 bash

## 管線架構 — 核心概念

```
[Auth] → Credential → Linked-Server Chain → Operation → Output → Stdout
```

每一層都**可選**,透過 `SqlSession` 物件串接。Operation 層自動被 Credential
+ Chain 的 context 包裝。

### 層 ↔ 檔案對應

| 層 | 檔案 | 負責 |
|---|------|------|
| Auth | `SqlSession.Open()` | Integrated Security (Kerberos) / SQL Auth (-u/-p) |
| Credential | `SqlSession.Impersonate()` | EXECUTE AS LOGIN + 自動 REVERT |
| Chain | `Chain.cs` | OPENQUERY (read) / EXEC AT (exec) 多層自動雙引號 escape |
| Operation | `Modules\*.cs` | 單一 responsibility 的 module,`Program.Dispatch` 分派 |
| Output | `OutputSink.cs` | `IOutputSink`:Stdout / Quiet / CSV / SqlDump / Tee / Null |
| Post | `ZipHelper.cs` | `--zip [password]` 在 sink close 後觸發 |

## CLI 設計原則 (寫新 flag 前先看)

1. **Position-independent parser** (`Options.Parse`):所有 flag 可任意順序,
   positional 自動收集後指派 `[0]=server, [1]=database, [2+]=moduleArgs`。
   寫新 flag 別假設位置。
2. **向後相容**:舊語法 (`-M impersonate sa`、`-M linkedserver dc01`) 經
   `NormalizeLegacyModules` 轉成新管線,不要移除這層。
3. **Help 兩層**:
   - `-h` / `--help` → `PrintShortHelp()`,只列 flag
   - `-hh` / `--help-full` → `PrintHelp()`,完整含範例
   - 新 flag 兩邊都要加。
4. **英文 stdout + 繁中 code comment**:使用者看到的字串(`Sink.Info` /
   `Sink.Error` / `Console.WriteLine`)一律英文;code comment 保留繁中。
5. **Quiet mode**:新增任何輸出前,想一下 `-q` 下該不該印。進度訊息走
   `Sink.Info`(quiet 模式會吞掉),錯誤走 `Sink.Error`(永遠到 stderr)。

## Operation modules — 寫新 module 的 checklist

1. 放在 `SharpMSSQL\Modules\` 下,`namespace SharpMSSQL.Modules`
2. `public static class XxxModule`,入口 `public static void Run(SqlSession s, Options opt)`
3. 走 chain:**不要**自己拼 SQL,用 `s.ExecChained()` / `s.ReadChained()` /
   `s.ExecReaderChainedToSink()`,它們會自動包 EXEC AT / OPENQUERY
4. 輸出用 `s.Sink`,**不要**直接 `Console.WriteLine`(會繞過 Quiet / CSV sink)
5. `Program.Dispatch` 加一個 `case` 分派,module 名用 `ToLowerInvariant()` 比對
6. `Options.PrintShortHelp()` + `PrintHelp()` 都加上新 flag
7. `SharpMSSQL.csproj` 加 `<Compile Include="Modules\XxxModule.cs" />`

## Output sinks — 重要常識

- **`IOutputSink` 介面**:`BeginResult(cols)` → `WriteRow(row[])` × N → `EndResult()`,
  外加 `Info` / `Error` / `Close`
- **DBNull 處理**:`StdoutSink` / `QuietStdoutSink` / `CsvSink` 都把 `DBNull` 印成 `""`;
  只有 `SqlDumpSink` 保留 `NULL` (因為要產合法 INSERT)
- **CSV**:RFC 4180 conditional quoting,只在值含 `,` `"` `\n` `\r` 時才加雙引號
- **`SinkFactory.Build`** 根據 `opt` 組合 Tee:stdout (或 Quiet) + 可選 file sink
- **`--zip`** 不是 sink,是 Program.cs 的 post-close hook (`MaybeZipOutput`),
  在 sink.Close() 之後把 output file 壓成 `.zip` 並刪原檔
- **Dual-mode 輸出模式**(由 `LinkedServerModule` 建立的 convention):
  - 一律用 `Info` 印 rich block(給人看;quiet 自動吞掉、CSV noop、SqlDump 變註解)
  - 若 `opt.Quiet || opt.OutputFormat 非空` → 另外呼 `BeginResult/WriteRow/EndResult` 補結構化 row
  - 需要 enum/table-ish 輸出又想兼顧人讀的 module 可以套這個模式

## CLR Assembly (cmdExec) — 特殊機制

- **XOR-embedded**:`cmdExec.dll` 被編譯 → 隨機 8-byte XOR key → byte[] literal
  貼進 `LoadDllModule.cs` 的 `<XOR-KEY-BEGIN>` / `<XOR-CIPHER-BEGIN>` 標記之間
- **Build pipeline**:`cmdExec-Assembly\Build.ps1 -Install` 編完 DLL、XOR、
  patch LoadDllModule.cs,再 `msbuild` 才會生效
- **Three-phase lifecycle** (`--init` / `--exec` / `--clean`):省掉每次重建
  ASSEMBLY 的 ~10 RTT。`--init` 需要 sysadmin (`sp_configure` 開 CLR);一般用
  `--impersonate sa` 配合
- **CLR identity dedup**:msdb 的 assembly 以 CLR identity(不是 T-SQL 名稱)
  去重。遇到 "Two versions cannot coexist" 要用 CLR identity sweep
  (雙 cursor 掃 `sys.assemblies` + `sys.assembly_modules`),見 `LoadDllModule.ClrIdentitySweep`
- **CREATE PROCEDURE batch 規則**:CREATE PROC 必須是 batch 第一條,所以用
  `EXEC('CREATE PROCEDURE ...')` 包起來送

## 常見陷阱

- **跑 stale exe**:改 code 後一定 `msbuild` 再測。Chinese 字顯示成 `?` = 跑到
  舊版 + console code page CP950 的雙重問題
- **`CREATE PROCEDURE` 不是 batch 第一條** → `EXEC('...')` 包起來
- **sp_configure 無權限** → 需要 `--impersonate sa`
- **Verbatim string `@"..."`** 內的 `"` 要用 `""` escape
- **`--zip` + positional 歧義**:`--zip` 後若跟非 `-` token 會被吃成密碼。
  推薦 `--zip=<pw>` 語法消歧義
- **PowerShell `[Reflection.Assembly]::LoadFrom(.exe)` 要用 `::Load([bytes])`**
  (Add-Type 不吃 .exe),測試 helper 時這個很常踩
- **`sys.linked_logins` catalog 爛**:需要 VIEW ANY DEFINITION,OSEP 低權限 user
  看不到;而且某些版本連 `uses_self` 欄位都抓不到 ("Invalid column name")。
  LinkedServerModule 乾脆**不查 catalog**,只信 OPENQUERY probe 的 SYSTEM_USER
  回傳值 — probe 成功就是地面真實
- **PowerShell `-shl` 碰到 byte 會溢位**:`$bytes[7] -shl 8` 結果是 0,不是 0x800。
  要先 cast `[int]$bytes[7] -shl 8`。驗證 zip header flag 時踩過一次

## 測試方式

- **沒有 unit test framework**。驗證靠:
  - `msbuild` 編譯通過
  - 對實體 SQL Server (dc01.corp1.com / appsrv01.corp1.com) 跑 smoke test
  - PowerShell `[Reflection.Assembly]::Load([bytes])` 載入 exe 當 library 呼叫
    內部 static method(常用來驗 ZipHelper、Chain escape 等純函式)

## 專案結構 (條列,配 README.md 的樹狀圖)

```
D:\Project\SharpMSSQL\
├── README.md                  使用者文件(有完整範例)
├── CLAUDE.md                  本檔(開發者工作手冊)
├── SharpMSSQL.sln
├── cmdExec-Assembly\
│   ├── cmdExec.cs             CLR assembly 原始碼
│   └── Build.ps1              編 DLL → XOR → patch LoadDllModule.cs
└── SharpMSSQL\
    ├── SharpMSSQL.csproj
    ├── Program.cs             Dispatch + MaybeZipOutput
    ├── Options.cs             CLI parser + help
    ├── Chain.cs               Linked-server chain 多層 escape
    ├── OutputSink.cs          IOutputSink + Stdout/Quiet/CSV/SqlDump/Tee/Null
    ├── SqlSession.cs          Open/Impersonate/SetChain + 低階 helpers
    ├── ZipHelper.cs           手刻 ZIP + 傳統 PKZIP 加密 (ZipCrypto)
    └── Modules\
        ├── IdentityModule.cs       預設身份識別 (本機或 chain 逐跳)
        ├── RawSqlModule.cs         --sql,走 OPENQUERY chain
        ├── XpDirtreeModule.cs      UNC 注入
        ├── XpCmdShellModule.cs     enable/disable/exec 都走 EXEC AT chain
        ├── SpOACreateModule.cs     OLE 整個 batch 當字串送
        ├── LoadDllModule.cs        CLR assembly + 三階段 lifecycle (--init/--exec/--clean)
        ├── ImpersonateModule.cs    列可 impersonate 的 login,含 PickBest
        └── LinkedServerModule.cs   列 linked server + OPENQUERY probe (身份+角色+PIVOT)
```
