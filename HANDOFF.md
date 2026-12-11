# BepisDB 維護交接

先讀 [AGENTS](AGENTS.md) 與 [架構](ARCHITECTURE.md)。這份交接用於說明修改入口、已鎖定行為、重現與驗證方式；不是允許任意改寫的待辦清單。

## 2026-11-25：SDK 2.0／Core 1.0 遷移（ADR-005，M2-2）

SDK 1.3.0 的 `IPluginHost`／`ICardImportProvider`／`IFolderAuthorProvider`／`ICookieSetupValidator`／`IPluginSettingsProvider` 全部換成 SDK 2.0 契約。對 BepisDB 網站的行為（URL、parser、cache schema、provider 語意）沒有改。

### 新的邊界

- `BepisDbPlugin` 只實作 `IPlugin`、`IArtworkSource`、`IAuthorSource`；名稱、版本、描述、更新網址與需求版本都來自建置產生的 `plugin.json`（`SceneGalleryPluginId=bepisdb`、`requires.core=1.0`）。
- 設定改由宿主管理：`destinationFolderName` 以 `SettingDefinition` 定義，舊 `settings.json` 只在宿主尚無值時經 `LegacyPluginSettingsReader` 匯入一次。Cloudflare cookie 不是使用者設定，改由 `SessionCookies` 存到 `session.json`（CurrentUser DPAPI，永不記錄）；不存在時才讀舊 `settings.json`，且從不寫回。
- 抓取改成一條 `IArtworkSource.FetchAsync(id, options, ct)`，回傳 `Found`／`Gone`／`Failed`；`PersistLocally` 取代 `saveToLocalCache`，`CanRefresh=false`。
- Cloudflare 檢查從「匯入頁事先問宿主」變成插件自己在 fetch 遇到 403／挑戰頁時觸發：`BepisDbWebViewChallengeSolver` 透過 Core 的 `WebViewPage` 在 manifest 宣告的 `account` slot（`AllowSeparate=false`，profile `bepisdb`）開視窗，讀回 `cf_clearance` 與 user agent。runtime 同時只允許一個檢查，完成後在新 session generation 重試一次；未完成則失敗並冷卻 60 秒。
- 關閉改用 `PluginOperationDrain`，`DisposeAsync` 不在宿主執行緒上等待（`Task.Run`），重複 Dispose 安全。
- 共享存放區：宿主依 `legacyStorageNames: ["BepisDB"]` 把舊資料夾搬到 `bepisdb`；`artworks.json` 格式不變。

### 測試

- `FakePluginContext`（新增）提供暫存 `StorageDirectory`、記錄式日誌、記憶體 `IPluginSettings` 與 manifest；`BepisDbPlugin.InitializeForTests` 可注入 fetcher factory、假 solver 與 `TimeProvider`。
- `PluginLifecycleTests` 涵蓋：未初始化／Dispose 後的 fallback、重複初始化、好心 challenge → 換 session 後重試、併發共用一次檢查、檢查後仍被挑戰只問一次、未完成時冷卻、solver 例外、NotFound→Gone、transport 失敗、cookies 換世代期間舊 fetcher 生命週期、shutdown 期限、preview→save、作者只讀快取、legacy cache 重抓。
- `CookieHttpFetcherTests` 改測 `BepisDbFetchResult` 分類（404、403 有／無 Cloudflare 標記、200 挑戰頁、其他 4xx、429／500／連線失敗 retry、schema error）與 caller 取消不影響其他 caller；移除已刪除的 `HasUsableCookiesAsync` 測試（挑戰改由 fetch 觸發）。
- `PluginSettingsSecretStorageTests` 改測 `SessionCookies`：舊 `settings.json` 明文讀入且不覆寫、`session.json` 優先、DPAPI 往返、竄改密文時只記錄安全警告、null／空值不加密、壞檔回退。
- `ArchitectureTests`：top-level 型別 inventory 換成 2.0 的型別群組（新增 challenge 群組）；公開介面清單改 `IPlugin`、`IArtworkSource`、`IAuthorSource`、`IAsyncDisposable`；公開方法清單改 2.0 入口；references 檢查改 SDK `2.0.0.0` 與 Core `1.0.0.0`；WebView2／`SceneGallery.PluginCore.WebView` 只允許出現在 `BepisDbWebViewChallengeSolver`。

### 驗證

由 subagent 實際執行，主對話只讀結果（2026-11-25）：

- `pwsh -NoProfile -File eng/Verify-Plugin.ps1 -NuGetConfig ../KoikatsuSceneGallery/eng/PackageValidation/NuGet.config -ArtifactsPath ../validation/plugin-platform-20261125/bepis-2 -PackagesPath ../validation/plugin-platform-20261125/bepis-2/packages`：**108 通過／0 失敗／0 略過**，輸出 `PASS: tests, contract dependencies, shipping output, and local documentation (SceneGallery.Plugin.BepisDb).`；TRX 在該目錄 `TestResults`。
- 第一次 gate 失敗於測試編譯：三處 `Assert.Throws` 對回傳 `Task` 的呼叫被 xUnit2014／CS0619 判為錯誤，改為同步 void lambda 後通過；測試專案同時補上與插件相同的 WebView2 C#/WinRT 投影屬性，消除 `MSB3277`（WindowsBase 版本衝突）。
- 正式 loader probe：`SceneGallery.PluginLoadProbe.exe --app <Debug 宿主輸出> <plugin.dll>` 先輸出 `Core: SceneGallery.PluginCore.dll v1.0.0.0 into the default context.`，再輸出 `PASS: bepisdb (SceneGallery.Plugin.BepisDb); ProviderId=bepisdb; capabilities=IArtworkSource,IAsyncDisposable,IAuthorSource,IPluginCapability,IProviderCapability; manifest=v0.0.0-dev; SDK=default context`。probe 在建置產物資料夾中的 DLL 上執行，沒有終止任何使用者行程，也沒有寫入任何 app 的 `Plugins\`。

### 宿主 loader 修正（主程式 repo）

Bepis 是第一個同時需要 Core 與 WebView2 的 SDK 2.0 插件，`eng/PluginLoadProbe` 因此暴露兩個宿主缺陷，已在主程式 repo 修正（詳見 `docs/handoffs/phase-136.md`）：

- `PluginLoadProbe` 讀取繼承自 `IProviderCapability` 的 `ProviderId` 時用 `Type.GetProperty`，介面不會回傳繼承成員，對 Bepis 直接 NullReferenceException；改為從宣告該屬性的介面讀取，並只比較相異的 id 值。
- `PluginLoadContext` 只把 `Microsoft.Web.WebView2.Core`、`Microsoft.Windows.SDK.NET`、`WinRT.Runtime` 交給 default context，漏了 CsWinRT 投影的 assembly 名 `Microsoft.Web.WebView2.Core.Projection`；插件自己的副本會留在插件 ALC，`CoreWebView2` 便有兩個型別身分，跨 Core 邊界呼叫會失敗。改為一併重導，且優先使用 app 目錄的副本。
- `PluginLoadProbe` 新增 `--app <宿主建置目錄>`：從 `Plugins\SceneGallery.PluginCore\` 把 Core 載入 default context，並以 app 目錄解析 WebView2／WinRT／WinAppSDK 組件，這樣需要 Core 的插件才能用正式 loader 驗證。

### 沒有驗證的部分

- 沒有對真實 BepisDB 發請求，也沒有真的完成一次 Cloudflare check；視窗本體、標題判斷以外的互動屬人工驗證。
- 沒有在主程式實機載入本插件（需使用者建置 Debug 宿主後啟動）。
- 沒有 commit、push、發布或遠端 CI。

## 建置與驗證

需求：Windows、.NET 10、PowerShell 7，以及能還原 `SceneGallery.PluginSdk 2.0.0`／`SceneGallery.PluginCore 1.0.0` 的來源。這兩個套件以主程式 `scripts/Pack-PluginPackages.ps1` 打進本機 feed `../KoikatsuSceneGallery/artifacts/local-feed`，尚未遠端發佈。不要把 credentials 提交到 repo。

```powershell
pwsh -NoProfile -File ./eng/Verify-Plugin.ps1
```

本機（套件未上正式 feed 時）明確使用既有 local-feed config、隔離輸出與套件 cache，不改 committed `NuGet.config`：

```powershell
pwsh -NoProfile -File ./eng/Verify-Plugin.ps1 -NuGetConfig ../KoikatsuSceneGallery/eng/PackageValidation/NuGet.config -ArtifactsPath ../validation/plugin-platform-20261125/bepis -PackagesPath ../validation/plugin-platform-20261125/bepis/packages
```

腳本執行全部 xUnit 測試及 NetArchTest，檢查 SDK 2.0.0 與 Core 1.0.0 皆為 compile-only、無 sibling ProjectReference、無外部 Compile 來源、shipping output 不含 SDK／Core／WebView2 DLL、`plugin.json` 欄位（含 `account` slot 不共用）正確，並驗證三份文件的本地連結。它固定 `DeployPluginToApp=false`，不會覆寫使用者正在載入的插件。

## 回歸證據

`PluginLifecycleTests` 的既有缺陷案例在舊 SDK 1.3.0 實作上曾先跑出失敗、再修正通過（2026-09-22 歷史，TRX 於工作區 `validation/plugin-refactor-*/bepis-*`）：

| 既有缺陷 | 失敗優先測試 |
| --- | --- |
| 更新 cookies 時提前 Dispose 使用中的 fetcher | `CookieReplacement_KeepsOldFetcherAliveUntilItsProducerFinishes` |
| 新 cookies 的 caller 加入舊認證請求 | `CookieReplacement_NewCallerDoesNotJoinOldSessionFetch` |
| 超時 producer 在 cache Dispose 後才完成，資料未落盤 | `Dispose_ProducerOutlivingDeadlineStillPersistsItsFinalResult` |
| Dispose 後仍接受新請求 | `Dispose_RejectsNewProducers` |
| 未 Initialize 就 Dispose 仍回傳普通 fallback | `DisposeBeforeInitialize_RejectsStatefulFallbacks` |

2.0 遷移後這些案例保留同一組 assertion（API 改名，語意不變）；`CookieReplacement_LateValidationChallenge…` 兩項因 SDK 1.x 的 cookie setter 已移除，改由 challenge 冷卻與 generation 測試取代。

## 尚須人工/外部確認

- 真實 BepisDB 與 Cloudflare 瀏覽器 check：`BepisDbWebViewChallengeSolver` 會開一個 WebView2 視窗，等標題變成 BepisDB 站名後讀 `cf_clearance`；需要人工完成一次。
- 宿主設定頁應顯示 `BepisDB` 且為已載入；舊 `BepisDB` 資料夾應被搬到 `bepisdb`。
- 維護人員新增功能時，先找 [架構](ARCHITECTURE.md) 表中對應層，補對應離線測試，再跑完整 gate。變更 public capability、package 形態或持久化格式時，必須另列相容性決策與遷移驗證。

## 歷史（SDK 1.x）

<details>
<summary>2026-09-22 至 2026-09-27 的交付與發版紀錄</summary>

- 2026-09-22：SDK 入口縮為轉接，新增 runtime、fetch coordinator、session owner、response parser 與 mapper；修正 cookie 更新提前 Dispose、新 caller 誤加入舊 fetch、遲到 challenge/validation 污染狀態；新增 shutdown admission 與單一 deadline。初版以 SDK 套件 `1.0.0` 驗證，source-only Common/Secrets 為 `0.2.0`。
- 2026-09-26：對齊 SDK 套件 `1.3.0`（assembly identity 仍 `1.0.0.0`）；加入 21 個 provider 型別的責任 inventory，**102/102** 通過。
- 2026-09-27：候選版 `v0.0.5`（SDK 1.3.0、Common/Secrets 0.2.0）本機 gate **102/102**；來源 commit `781bc35` 推送後 Build CI 與 Release CI 通過，[GitHub Release v0.0.5](https://github.com/LowTechMaker/BepisDbPlugin/releases/tag/v0.0.5) 發佈單一 DLL（SHA256 `00f046a03e63e3a4c750ae53c6ac2e85717a6cc34924fb36333f0dfa56686d30`）。該 DLL 是 SDK 1.x 產物，不能載入 SDK 2.0 宿主。

</details>
