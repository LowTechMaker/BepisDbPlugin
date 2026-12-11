# BepisDB 插件架構

此插件使用 `SceneGallery.PluginSdk 2.0.0` 與 `SceneGallery.PluginCore 1.0.0`（ADR-005）。兩者都是 compile-only，runtime 由宿主提供唯一實體；插件目錄只有本插件 DLL 與建置產生的 `plugin.json`。新增功能應沿既有分層擴充；不建立跨 provider 的通用基底類別。所有 implementation type 都是 internal，只有 `BepisDbPlugin` 對 host 公開。

## 依賴與責任

```mermaid
flowchart TD
  SDK[BepisDbPlugin SDK 轉接] --> Runtime[BepisDbRuntime 組裝與生命週期]
  SDK --> Solver[BepisDbWebViewChallengeSolver 瀏覽器檢查視窗]
  Solver -. implements .-> SolverApi[IBepisDbChallengeSolver]
  Runtime --> SolverApi
  Runtime --> Coordinator[BepisDbFetchCoordinator 查詢與快取政策]
  Runtime --> Session[BepisDbSessionOwner cookies 世代與 leases]
  Runtime --> Cookies[SessionCookies 工作階段持久化]
  Runtime --> Drain[Core PluginOperationDrain]
  Coordinator --> Session
  Coordinator --> Cache[ArtworkDiskCache provider 資料]
  Coordinator --> Mapper[BepisDbCardMapper]
  Session --> Fetcher[IBepisDbFetcher]
  HTTP[CookieHttpFetcher] -. implements .-> Fetcher
  HTTP --> Parser[BepisDbResponseParser 與 API DTO]
  Cache --> Persistence[Core persistence primitives]
```

| 邊界 | 應負責的內容 | 禁止承擔的內容 |
| --- | --- | --- |
| `BepisDbPlugin` | SDK capability（`IArtworkSource`、`IAuthorSource`）、設定定義、呼叫轉接 | HTTP、JSON、cache dictionaries、關閉狀態機 |
| `BepisDbRuntime` | 組裝、挑戰閘門與冷卻、operation admission、唯一 shutdown owner | 解析 API body、provider mapping、WebView2 |
| `BepisDbFetchCoordinator` | artwork 去重、預覽轉存、從快取推導作者、挑戰後重試一次 | 建立 HTTP transport、WebView2、反向依賴 runtime |
| `BepisDbSessionOwner` | cookie snapshot、世代、lease、transport retirement | HTTP retry、API parsing、快取 schema |
| `CookieHttpFetcher` | HTTP、限速/retry、失敗/Cloudflare 分類（`BepisDbFetchResult`） | SDK 轉接、cache 決策、持有 runtime |
| `BepisDbWebViewChallengeSolver` | 在 `account` profile 開啟檢查視窗並讀回 `cf_clearance` 與 user agent | 任何 cache/session 決策 |
| Parser / Mapper | 純解析與 provider→SDK/快取資料轉換 | 網路、runtime、檔案 I/O |
| Cache / SessionCookies | 現有 JSON schema、DPAPI 保護與 provider 語意 | 反向呼叫 coordinator、HTTP、入口 |

具體依賴由 [ArchitectureTests](SceneGallery.Plugin.BepisDb.Tests/ArchitectureTests.cs) 檢查，包含一般建構、static call、async body 的負例自測；selector 必須選到預期數量，不能靠空集合通過。完整 top-level 型別 inventory 包含本插件根命名空間及其子命名空間，將 adapter、workflow、transport、challenge、storage、parser/mapper 明確列出；新增型別必須先決定責任群組，再補對應的依賴限制，不能靠未被 selector 選中來繞過檢查。

## 生命週期與設定

- `InitializeAsync` 只做宣告與建立物件、不做網路 I/O：定義設定 `destinationFolderName`、匯入舊設定、建立 runtime、註冊 `IArtworkSource` 與 `IAuthorSource`（同一物件）。
- 設定由宿主管理（`IPluginSettings`）。SDK 1.x 的 `settings.json` 只在宿主設定尚無值時匯入一次，且只取已定義的鍵（目的地資料夾）；Cloudflare cookie 不是使用者設定，由 `SessionCookies` 另讀。
- 儲存資料夾由宿主依 manifest 的 `legacyStorageNames`（`BepisDB`）一次性搬到 `bepisdb`；`artworks.json` 的欄位與 key 不變。

## 查詢、cookies 與 Cloudflare 檢查

1. Runtime 對 cache/read/start 的同步區段取得 operation admission；實際共享 producer 另外被追蹤至 mapping 與 cache publish 完成。
2. coordinator 先讀可用 cache；`PersistLocally=true` 可直接轉存先前預覽，無須再發請求。無 Title 的舊 cache 必須重新抓取。
3. cache miss 取得目前 session lease。去重 key 是 artwork ID、是否存檔、session generation；只有勝出的 lazy 啟動 producer，未採用的 lease 立即釋放。
4. producer 使用 runtime shutdown token；每個 caller 只對共享 Task 使用 `WaitAsync(callerToken)`。取消一位 caller 不取消其他 caller，也不阻止 producer 落盤。
5. fetcher 回傳 `BepisDbFetchResult`：`Found`、`NotFound`（→ `Gone`）、`Failed`、`ChallengeRequired`。Cloudflare 是獨立狀態，不是「不存在」也不是暫時失敗，且不會寫入負快取。
6. 遇到 `ChallengeRequired`，coordinator 呼叫 runtime 的挑戰委派（帶上被挑戰的 generation）。runtime 同一時間只執行一次檢查，由 `IBepisDbChallengeSolver` 開視窗：
   - 被挑戰的 generation 已被取代 → 直接重試（別人已解決）。
   - 檢查完成 → 以新的 `SessionCookies` 取代 session（舊 transport 退休，等最後 lease 結束才 Dispose），存入 `session.json`，coordinator 在新 generation 重試**一次**；仍被挑戰則回報 `Failed`，不再詢問。
   - 檢查未完成或失敗 → 回報 `Failed`，並在 `ChallengeCooldown`（60 秒）內讓後續 fetch 直接失敗，不重開視窗。
7. 舊 generation 可回傳給原 waiter，但不能覆寫新 cache；只有實際發布到 cache 的結果才能宣稱 `IsSavedLocally=true`。

session 透過 narrow factory `Func<SessionCookies, IBepisDbFetcher>` 建立 transport；測試可注入可控制完成時機的 fetcher 與假的 solver，無須打真實 API 或開視窗。

`session.json` 保存 `cfClearanceCookie`（CurrentUser DPAPI，永不記錄）與 `userAgent`；不存在時讀 SDK 1.x 的 `settings.json`，且從不寫回舊檔，因此回滾到 1.x 插件仍可用。

## 取消與關閉

`BepisDbRuntime` 是唯一資源 owner。由 Core 的 `PluginOperationDrain` 關閉 admission、取消 shutdown、使用同一個 10 秒 deadline drain，接著 teardown session transports，最後才 Dispose cache 和 CTS。挑戰視窗屬於被追蹤的 producer，shutdown token 取消時視窗關閉。超時可強制 teardown execution；忽略取消的 producer 若仍未結束，persistence 延後到 execution cleanup 與最後 producer 都終結再處理。

不可在 operation-count lock 或 session lock 內呼叫外部 Dispose。重複 Dispose 不得重複回收 transport。Dispose 後的新查詢應拋出 `ObjectDisposedException`。`Completion` 是 runtime 內部的完整清理完成信號。

入口也保存 disposed 狀態：即使尚未 Initialize 就 Dispose，後續 stateful 呼叫與 Initialize 也必須被拒絕。未 Dispose、尚未 Initialize 的原有 `Failed`／`null`／預設值 fallback 則保持相容。重複 Initialize 在建立新 runtime 前拒絕，不能替換或遺漏原 owner。

## 相容性與 provider 政策

- Provider ID 固定 `bepisdb`，categories/composite ID 及 URL/資料夾解析規則不改。匿名 uploader 仍映射成 `Anonymous` / `0`；rating 仍為 AllAges。
- 作者資訊只從 artwork cache 推導。BepisDB 沒有獨立 author API，`forceRefresh` 不會因此發新請求；`CanRefresh=false`。
- 只保留既有 `destinationFolderName` 設定鍵；空值仍表示略過 provider 子資料夾。`UsesRatingFolders=false`。
- `artworks.json` 的原有欄位與 key 不變。HTTP 404、schema failure、transient failure、Cloudflare 挑戰不可混為同一種結果；目前不因新失敗建立 artwork 負快取，歷史 Failed entries 的七天 TTL 保持相容。
- 共用 persistence 只負責 generation/debounce/atomic-write/retry/disposal；entry schema、TTL、keys 與邏輯 mutation 留在本 repo。不得改成共享泛型 cache policy。
- 發布內容不包含 SDK、Core、WebView2、host、其他插件或測試 DLL。

## 常見擴充位置

| 需求 | 修改位置與必要驗證 |
| --- | --- |
| Bepis API 欄位變動 | API DTO + ResponseParser + CardMapper；離線 schema/映射測試 |
| HTTP retry / Cloudflare 判斷 | CookieHttpFetcher + 既有 injected-handler 測試 |
| cookies/session 行為 | SessionOwner + PluginLifecycleTests；包含換世代與遲到結果 |
| 挑戰視窗行為 | BepisDbWebViewChallengeSolver；完成判斷（標題）有純函式測試，視窗本身需人工驗證 |
| 預覽、作者推導、快取命中 | FetchCoordinator + preview→save、legacy cache regression |
| 新設定 | `BepisDbPlugin` 的設定定義 + Runtime；保持舊 JSON 與秘密欄位保護 |
| 關閉流程 | Runtime wiring；共用 primitive 變更應在 Core 完成，先保持既有 producer/deadline 測試 |

變更邊界前在本文件補記決策與相容性理由；跨 repo primitive/SDK 變更需要同步所有 consumer 驗證，不能把 sibling source link 放進插件專案作為捷徑。
