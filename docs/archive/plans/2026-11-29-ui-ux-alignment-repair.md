# Crystalfly UI/UX 对齐修复实施方案

> **给 Codex：请实施并验证以下 19 项，不要只返回另一份计划。** 按批次逐项处理，`- [ ]` 表示待验收。若环境有 `superpowers:executing-plans`，可按其逐项执行；没有该技能也不影响执行。无需前序聊天或在线服务。

**目标：** 用户看到的焦点、点击位置、数据范围和按钮文案，必须与实际执行的动作一致。先修能误提交、误切页或让主操作消失的问题，再修信息和布局偏差。

**架构：** 在现有 Avalonia 视图、窗口事件处理和所属 ViewModel 中做最小修改。布局由视图负责；动作可用性、显示数据和执行分支共享已有状态；文件与安装保护继续由原服务负责。保留两款游戏有意不同的界面，不做全局重设计。

**技术栈：** Windows、.NET 10、Avalonia、Semi/Ursa、CommunityToolkit.Mvvm、xUnit、Avalonia.Headless.XUnit。以当前分支的中央包版本为准，不升级依赖。

**依据：** [仓库协作约定](../../../AGENTS.md)、[产品设计](../../design.md) §11.3–11.6，以及 2026-11-29 工作树评审。原报告如在本机，见 `artifacts/ui-ux-alignment-20261129/report.html`；该目录被 Git 忽略，**不是执行前提**。编号按原报告顺序固定，不等于实施顺序。

## 执行前提和边界

- 在仓库根目录运行 `git status --short --branch`，先检查相关文件的现有差异和未跟踪文件。评审对象含尚未提交的 `SaveWorkspaceView`、`SaveSlotFace`、`SaveGalleryViewModel` 以及既有的 `MainWindow` 修改。就地接续；不要清理、覆盖、回退用户的改动。若换了检出版本且整块功能缺失，标记对应项“基线不符”，不要凭本方案重建功能。未经另行要求不提交、不推送、不发布版本。
- 下文 `Views/`、`ViewModels/`、`Styles/` 相对于 `src/Crystalfly.App/`；测试文件名位于 `tests/Crystalfly.App.Tests/Ui/` 或 `ViewModels/`。以符号和绑定定位，行号仅是原报告的快照。共享本地化资源在 `ViewModels/LocalizationViewModel.cs`；优先复用语义正确的键，新增时同时补中英文。
- **证据分级：**“实测”是上轮截图、控件测量、按键或命中测试；“源码”是调用链或绑定已核对，不等于逐项桌面复现；“待复现”是时序或字体/高度边界。后两类先用最小夹具确认。若当前版本已正确，记录具体输入和通过的断言，不为凑满 19 个 diff 硬改。
- **测试方式：** 行为缺陷先在最接近的现有测试里写下失败的断言，再修，再用同一过滤器转绿；代表性截图验证纯排版和文案，不为每个资源字符串写测试。按批复用未失效的结果，不重跑全套、不自动做第二轮审计。英文测试应走正式语言切换入口；只改 `Loc.Apply()` 的夹具可能遗留中文快照值，不能据此扩展范围。
- 所有交互使用临时目录、合成实例、合成 DAT、模拟队列/下载回调；不要操作真实账号、目录、游戏或存档。保留目录确认、路径和哈希校验、回滚、取消、导入备份、脏存档保护及运行中守卫。此次不更改 Core 的安装、匹配、导出或启动策略。

## 审查重点

1. **键盘焦点和动作一致**：断言按键前实际焦点与按键后的返回值，而非只检查焦点框或 `CanExecute`（01、13、19）。
2. **看得见不等于点得到**：检查完整边界和命中对象；开关测滑轨而非带文字的整控件中心（02、03）。
3. **首次启动不靠计时猜测用户速度**：目录流程未结束或窗口已关闭时，引导不得冒出来（12）。
4. **标签与本次动作使用同一状态**：覆盖离线回调缺失、锁定的是非选中行、筛选为零但仍有安装记录的情况（04、06、07）。
5. **显示改动不能削弱数据保护**：取消模组匹配、发现游戏进程、取消或延迟完成存档导入，都不得产生意外写入（11、15、17）。

---

## 批次 A：先修三个实测的操作障碍

- [ ] **01｜Enter 服从焦点，而不是无条件确认。** `Views/Dialogs/{TextInput,AccentColor,CommunityLink,HistoricalManifest,ModCatalogMatch,ModPackEditor,SteamGuard}DialogView.axaml`。重命名实测：将“练习 A”改为“练习 B”，输入框按 Tab 到“取消”，Enter 返回了“练习 B”，预期为 `null`。其余六处有同型根级绑定，逐个核对。移除会覆盖子按钮的根级 Enter；单行输入框需要快捷提交时，将其限定在该输入框，复用原命令和校验。列表、下拉框、调色器先处理自身输入；保留 Escape、原始焦点和危险确认默认取消。**验收：** 用真实 overlay、`window.KeyPress/KeyRelease`，先断言当前焦点确为“取消”，再断言结果为取消且提交次数为 0；确认按钮仍只提交一次，输入框有效值可提交、非法值保持打开。保留 `Community_edit_form_keeps_invalid_input_open_and_saves_with_enter`。不要用直接执行 VM 命令代替案件复现。测试落点：`UiUsabilityRegressionTests.cs`。
- [ ] **02｜长实例名不能挤走启动操作。** `Views/MainWindow.axaml` 的 `LaunchPageGrid` 左栏、`SelectedInstance.Name`、`LaunchPrimaryActions`。900×600 DIP、中文、`string.Concat(Enumerable.Repeat("练习实例", 48))`：合法的 192 字符名称曾将三个按钮顶边挤到 Y=801、853、905。将左栏名称最多显示两行，溢出省略，完整名称保留在 Tooltip/可访问文本；为底部按钮组保留固定可视位置。不要修改名称限制、窗口最小尺寸或全局字号。**验收：** 三个按钮在同一 900×600 窗口中完整可见、等宽、高 44 DIP；在可用状态下，三个中心分别命中自身或子元素。短名称和宽窗的社区栏继续通过 `LaunchLayoutAlignmentTests.cs`，没有标题截断时也不预留两行空白。
- [ ] **03｜浮动切换条不得截获速通开关。** `Views/MainWindow.axaml` 的 `SpeedrunWorkspace`、`SpeedrunScrollContent`、`cfp-speedrun-tab-switch`、`RuntimePatchesTextMasher`。900×600、英文、选中 RuntimePatches 环境时，滑轨点 `(549,568)` 命中了 `Activity`；开关整控件中心 `(575,568)` 却命中开关。保留页底居中切换条、距底 16 DIP、收藏栏独立滚动。在紧凑高度，把**中央配置的可见、可点击视口**与浮条区隔开；可从历史设计的 80 DIP 安全带出发，但只加滚动末尾 padding、提高 ZIndex 或让浮条点击穿透均不足以验收。宽屏不要无条件多出空带。**验收：** 初始与滚动后，可见滑轨没有一部分被浮条截获；若需滚动，能把完整开关及最后一条说明滚到浮条上方。用 `InputHitTest` 再点滑轨，断言开关切换且仍在“环境”；再点“赛况”可正常切页。用布局换算滑轨相对坐标，不把旧的绝对像素写成通过条件。保留 `SpeedrunWorkspaceLayoutTests.cs` 的侧栏边缘/独立滚动，以及 `DocumentationScreenshotTests.UiScan.cs` 的活动页固定状态栏约束。

## 批次 B：让用户清楚将要执行的动作

- [ ] **04｜丝之歌的安装确认区分入队与直接安装（源码＋已有离线回归）。** `Views/Dialogs/ThunderstoreConfirmationDialogView.axaml`、`ViewModels/ThunderstoreViewModel.cs::ConfirmInstallAsync`、`MainViewModel.Games.cs` 的生产回调。让确认文案与执行共用判据 **`isOffline() && installOffline is not null`**：成立时“从缓存安装 / Install from cache”；其余保留“加入下载队列 / Add to download queue”。这是“尝试安装”，不是缓存命中承诺。必要时刷新绑定或令过期预览失效，不改变动作分支。**验收：** 实际确认按钮文案与计数回调配对：在线只 enqueue；离线且提供安装回调只调用该回调、网络请求数为 0；离线但无回调沿用原分支。目标变更、缓存不足及失败不出现成功反馈。复用 `ThunderstoreViewModelTests.cs` 的 `Cached_catalog_filters_and_offline_confirmation_preserve_author_text_and_bind_target`，补按钮层验证。
- [ ] **11｜同名模组候选必须可以区分（源码＋既有同名夹具）。** `Views/Dialogs/ModCatalogMatchDialogView.axaml`、`ViewModels/Dialogs/ModCatalogMatchDialogViewModel.cs`。现有测试造出同名 `DebugMod`、同版本 `1.5.78`、同 Loader 的 `debugmod-test` 和 `debugmod-alt`；程序能按 ID 选，人只能看到完全相同的两行。保留主名称/版本，第二行显示完整唯一 ID；有可读来源可一并显示，不能用来源代替 ID。键盘和辅助技术也应能区分候选。**验收：** 从实际列表按可见 ID 区分并选中第二项，确认返回该 ID，取消则无匹配写入；单候选自动匹配不变。沿用 `MainViewModelStateTests.cs::Adopted_external_mod_prompts_when_multiple_catalog_candidates_match`，不要改匹配算法或收据格式。
- [ ] **15｜运行中实例不提供“强制启动”（源码）。** `Views/MainWindow.axaml.cs::ShowLaunchIssuesAsync`、`ViewModels/MainViewModel.cs::IsSelectedInstanceRunning`、`Views/Dialogs/LaunchIssuesDialogView.axaml`。问题详情仍可打开；选中实例正在运行时，标题/正文说明“实例已经在运行”，提供关闭而非无效的红色主按钮，也不要引导忽略该限制。用已有运行状态与原预检条件组合，不重定义所有问题的严重度。**验收：** 仅 `GameAlreadyRunning` 及其与普通警告并存时，详情都不能强制；未运行且原本允许强制的情况仍可走原确认；确认期间游戏才启动时，执行层进程检查仍拒绝。用 `DialogViewModelTests.cs`/`LaunchReliabilityTests.cs` 与 UI 夹具，不启动真实游戏。
- [ ] **17｜存档导入确认准确区分来源、目标、主动作（源码）。** `Views/MainWindow.SaveTransfers.cs::ImportSaveFileAsync` 调 `MainWindow.axaml.cs::ShowConfirmationAsync(title, message, target, viewModel, …, confirmText, …)`。当前第三个位置参数是“继续”，所以目标信息区也出现“继续”。保留正文中的**完整目标槽位**（含档案前缀）、覆盖/自动备份提示和版本警告；把已选 DAT 路径作为本地确认信息，主按钮用命名参数 `confirmText: model.Loc["SaveImport"]`。长路径用既有可换行/滚动区，不加入日志或遥测。**验收：** 用户能区分源文件和将覆盖的槽，取消后两边字节不变；选择期间编辑器/目标变化或游戏开始运行，不写入旧目标；成功走原导入备份链。复用 `SaveGalleryTests.cs`、`SaveEditorRenderingTests.cs` 的临时存档；不改 `NamedSnapshotService`。

## 批次 C：目录发现、首次引导和按钮顺序

- [ ] **12｜首次启动串行展示发现与引导（时序待复现）。** `ViewModels/InstancesViewModel.cs::CompleteGameDirectoryInitializationAsync`、`MainViewModel.cs::InitializeAsync`、`Views/MainWindow.axaml.cs` 的事件订阅/退订、`Views/MainWindow.InstanceHandlers.cs::ShowGameDirectoryDiscoveryAsync/ShowOnboardingAsync`。当前的事件处理器直接发起异步显示，`Task.Delay(500)` 不是“目录流程结束”。先用临时首次安装状态把发现框保持打开。若复现，优先在窗口持有**本次顶层发现流程的 Task**，首次引导等待它真正完成；覆盖重新扫描、选目录、空目录确认、Steam 风险子对话框。后者经独立事件触发，不能把首个弹窗返回误作整条流程结束。顶层去重不要让递归扫描等待自己的 Task。窗口关闭或 `DataContext` 更换则丢弃旧请求；无目录发现时引导直接出现。**验收：** 用可控完成信号/Dispatcher，不靠延长 sleep。暂停发现流程时同一宿主只有发现框；跳过或完成后引导只出现一次；关闭窗口不会迟到补弹。手动重新打开引导和“已完成不再自动弹”保持原义。测试：`OnboardingTests.cs`、`GameDirectoryFirstUseTests.cs` 加一个宿主交互用例。无需全局弹窗队列。
- [ ] **13｜点击目录行与勾选是同一动作（源码）。** `Views/Dialogs/GameDirectoryDiscoveryDialogView.axaml`、`ViewModels/Dialogs/GameDirectoryDiscoveryDialogViewModel.cs`、`ViewModels/GameDirectoryItemViewModel.cs::GameDirectoryCandidateItemViewModel.IsConfirmed`。使复选框覆盖名称和路径点击区，保留长路径的省略和提示；行高亮不能冒充已勾选。确认命令应有稳定实例，`CanExecute` 取决于**至少一项已勾选**，最后一项取消也要即时刷新。若订阅候选变更，随对话框释放。**验收：** 点名称、点路径、键盘 Space 分别只切换一次；零项时确认禁用且不能关窗；两项中只勾 B，只有 B 会进入后续登记/风险确认。保留“暂时跳过”。
- [ ] **14｜发现对话框使用当前游戏名（源码）。** `MainWindow.InstanceHandlers.cs::ShowGameDirectoryDiscoveryAsync` 目前直接读取写死游戏名的 `GameDirectoryDiscoveryTitle`。把该键改为中英文 `{0}` 格式，使用 `loc.Culture` 和 `SelectedGameName` 格式化。检查直接消费这一键的所有调用方，含 `DialogLayoutRegressionTests.cs` 的夹具。**验收：** 两款游戏分别出现自己的本地化名称；界面不显示字面量 `{0}`；不改 `ScanGameDirectoriesAsync` 的 AppID、目录扫描及注册策略。
- [ ] **05｜实例搜索区分三个空状态（实测）。** `Views/MainWindow.axaml` 的实例选择页、`ViewModels/InstancesViewModel.cs::ApplyInstanceFilter`、`MainViewModel.SearchText`。① 未登记目录：扫描/添加目录；② 已登记但当前目录无实例：提示此目录为空，可刷新/添加；③ 当前目录有实例但筛选后为零：提示“没有匹配的实例”，提供“清除搜索”。用当前目录的源集合与 `VisibleInstances` 判断，兼顾集合刷新和空白搜索，不从左栏摘要数字倒推。复用原搜索 setter，让清除重新过滤，而非重新扫描。**验收：** 1 个目录、2 个实例、无匹配词，只显示③；清除后恢复 2 行、不切目录；①②不显示无意义的“清除”。任何状态都不再引导去设置页选版本根目录。
- [ ] **19｜退出、次要动作、主要动作顺序一致（设计规范）。** [产品设计](../../design.md) §11.3；`Views/Dialogs/{ApplicationUpdate,GameDirectoryDiscovery}DialogView.axaml`。更新可用/失败时，从左到右及相应 Tab 顺序为“稍后 → 跳过此版本 → 更新/重试”，初始焦点仍为安全的“稍后”；下载/校验时的取消、启动更新器后的限制仍由原 VM 控制。目录发现把“扫描”“添加文件夹”放到候选列表旁的工具区，底部只保留“暂时跳过 → 添加所选目录”，与 13 同次编辑。**验收：** 900×600 下用键盘遍历可见按钮，匹配视觉顺序；长错误、长发布说明不挤掉底栏；“稍后”与“跳过此版本”的持久化行为不互换。复用 `DialogLayoutRegressionTests.cs`。

## 批次 D：市场安装计划与双游戏模组界面

- [ ] **16｜长批量摘要不能挤没安装计划（布局待复现）。** `Views/Dialogs/MarketInstallDialogView.axaml`、`ViewModels/Dialogs/MarketInstallDialogViewModel.cs`；选择快照来自 `MainViewModel.MarketSelection.cs` 与 `Views/MainWindow.DownloadHandlers.cs::OpenMarketInstallDialog`。弹窗最高 480 DIP，原摘要位于滚动区外的 Auto 行。单选保留模组名；多选在固定头部只显示数量，将完整名称移入现有滚动体。数量从本次已校验的选择快照取，不拆解用 ` + ` 拼成的字符串，不把 Loader/传递依赖算作用户选项。**验收：** 用约 200 个合成中英文长名称（含带 `+` 的名称）和两个目标实例，在 900×600 中滚动体仍有可操作高度，可切到第二个目标、读最后一项；底部取消/安装无需滚动便可触达。保留无可用目标、计划阻断、忙时不能提交/重复提交以及生成中切换目标的约束。测试：`ModMarketRenderingTests.cs`。
- [ ] **18｜英文依赖徽标和名称列对齐（字体度量待复现）。** `MarketInstallDialogView.axaml` 的 `PlanItems` 行固定列宽 72 DIP，徽标左右留白共 16 DIP；原评估 `Dependency` 需要约 66 DIP 文本宽。先在真实主题/字体的 headless 渲染中测量。若超出，局部采用能容纳实际最长类型的统一列宽（84 DIP 是起测值，不是验收值），或让同一列表共用测出的列宽。不要让每行自行决定第二列起点，不缩全局字号。**验收：** `Dependency`、`Loader`、主 Mod 等所有实际类型文字不裁切；同一列表各行名称起点相同，版本/状态不被挤出。与 16 共用安装计划夹具及截图。
- [ ] **06｜锁定按钮描述的是该行将执行的动作（源码）。** `Views/ThunderstoreView.axaml` 的 `PinInstalledRow`，配合 `ViewModels/ThunderstoreTranslationViewModels.cs` 和 `ThunderstoreViewModel.Translations.cs` 的行数据。未锁定用 `TsPin`，已锁定用 `TsUnpin`；Tooltip 与 `AutomationProperties.Name` 同源，依据**这行**的 `Pinned`，不是当前详情的 `SelectedInstalled`。**验收：** 两行状态相反，详情选中 A，B 的按钮仍报告 B 的正确操作；操作并刷新后标签翻转，切语言也更新。不要改 `TogglePinnedCommand` 的版本锁定逻辑。测试：`ThunderstoreUiTests.Installed.cs`。
- [ ] **07｜整合包页显示实例总模组数，不受已安装页筛选影响（源码）。** `Views/ThunderstoreView.axaml` 的 `PresetsWorkspace` 将 `InstalledMods.Count` 改为已有 `InstalledCount`，后者按 `Installed` 计数且排除 Loader。**验收：** 安装记录含 1 个 Loader、2 个模组，搜索到 1 项或 0 项再切整合包，摘要都为 2；清搜索或重新载入后准确。只改展示，导出仍读完整收据；不要为了数字相等改变导出文件是否含 Loader。可与 06 共用测试数据。

## 批次 E：摘要标签、背景范围、存档可访问性

- [ ] **08｜实例概览的版本值配版本标签（截图＋源码）。** `Views/MainWindow.axaml` 的 Overview 第一行，右侧是 `SelectedInstance.DisplayVersion`，左侧应改用已有 `Loc[MarketBuild]`（中“游戏版本”，英“Game build”），不改导航词 `NavVersions`。**验收：** 有已知版本的实例，概览形成正确键值对，导航“实例 / Instances”不变。构建及一张受影响截图即可。
- [ ] **09｜全局背景不要显示实例标题（截图＋源码）。** 同文件常规设置的背景预览区，将 `BackgroundInstanceName` 的可见性限定为 `Settings.IsEditingInstanceBackground`；全局时只保留范围切换及 `BackgroundScopeStatus`，不重复写“全局”。**验收：** 全局有/无实例均不显示实例名或“未选择实例”，仍可设置全局背景；切到实例范围显示正确名称及独立/继承状态；无实例不能选择该范围。仅改显示，保留 `SettingsViewModel` 的存储路径、删除/回退语义。复用 `BackgroundAppearanceViewModelTests.cs` 或截图夹具，不新增纯文案测试。
- [ ] **10｜存档槽把可见数值也提供给辅助技术（绘制与自动化属性已核对，未做读屏实测）。** `ViewModels/SaveGalleryViewModel.cs::SaveSlotCard.AccessibleName/Relocalize`、`Views/SaveWorkspaceView.axaml`；以 `Views/Controls/SaveSlotFace.cs::DrawBand/DrawPortrait` 实际绘制内容为准。保留槽号、地区、游玩时长与现有操作 `HelpText`；在可访问文本中加带本地化单位的**已显示**数值：生命上限（此处读的是 `maxHealth`，不是当前生命）、对应游戏货币，以及丝之歌的碎片。零是有效值，缺失不读；空槽、损坏槽、只读快照不虚构统计。**验收：** `SaveGalleryTests.cs` 的两款游戏夹具分别断言槽按钮的实际自动化属性，区分 0 与缺失，切换语言后刷新；键盘方向和返回原槽的焦点不变。不更改任何存档字节或可见卡面布局；属性验证不等于读屏器实测。

## 定向验证与本地交付

1. 每批先选择上文点名的具体方法和新增的回归，例：

   ```powershell
   dotnet test tests/Crystalfly.App.Tests -c Release --filter 'FullyQualifiedName~Community_edit_form_keeps_invalid_input_open_and_saves_with_enter|FullyQualifiedName~Launch_cards_actions_and_community_align_without_overlapping'
   ```

   这只是已有用例的示例，不能替代新增的失败复现。调整过滤器以命中新方法；核对报告里确实有测试执行，记录通过/失败/跳过及截图路径。改过测试代码先构建，不在陈旧产物上用 `--no-build`。纯视觉变化用代表性窗口（900×600、默认 1100×720；影响宽布局时补 1280×720 或 1920×1080），不是所有组合的笛卡尔积。证据写入新的 `artifacts/ui-ux-alignment-fix/`，保留旧证据。
2. **执行修复的人**在定向检查通过后，按 `AGENTS.md` 在本机完成一次交付。关闭已安装的 Crystalfly（不要强杀或丢弃未保存工作）；从仓库根执行：

   ```powershell
   pwsh -NoProfile -File .\scripts\build-and-install.ps1 -UnsignedLocal
   ```

   确认退出码为 0 后再核对文件。本仓库安装器复制 `artifacts/publish/win-x64`，不是 `bin/`，也不是带 `portable.flag` 的便携目录。以下只读比对每个发布文件（含子目录），不删除任何安装器专有文件或用户数据：

   ```powershell
   $ErrorActionPreference = 'Stop'
   $src = (Resolve-Path 'artifacts/publish/win-x64').Path
   $dst = 'D:\Program Files\Crystalfly'
   if (-not (Test-Path -LiteralPath (Join-Path $src 'Crystalfly.App.exe') -PathType Leaf)) { throw '找不到发布主程序' }
   $files = @(Get-ChildItem -LiteralPath $src -Recurse -File -Force)
   $bad = @(foreach ($f in $files) {
       $rel = [IO.Path]::GetRelativePath($src, $f.FullName)
       $target = Join-Path $dst $rel
       if (-not (Test-Path -LiteralPath $target -PathType Leaf)) { "缺失：$rel"; continue }
       if ((Get-FileHash -LiteralPath $f.FullName -Algorithm SHA256).Hash -ne (Get-FileHash -LiteralPath $target -Algorithm SHA256).Hash) { "不一致：$rel" }
   })
   if ($bad.Count) { throw ($bad -join [Environment]::NewLine) }
   "匹配：$($files.Count) 个发布文件；缺失/不一致：0"
   ```

   若 Codex 在云端/非 Windows、应用仍在运行、缺 UAC 权限或安装工具：仍交付可完成的修改与验证，**标记本地安装未完成**并给出本机续跑命令，不伪报成功或改装到其他路径。
3. 最终按 `01–19` 出具对账表：`编号 | 已修复／当前已正确／未复现／受阻 | 改动位置 | 证据`，并附定向测试及安装哈希摘要。只完成前三项不算整份方案完成；未复现和受阻不计作已修复。上轮的 **39 项通过＋4 个临时观测**是诊断基线，不可拿来代替修复后的结果。
