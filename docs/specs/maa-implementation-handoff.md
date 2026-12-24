# MaaFramework 迁移开发与交接说明

| 版本 | 编制 | 状态 |
| --- | --- | --- |
| v0.2 | 莫洛(陆军版) | 评审稿，待批准后分派 |

[技术设计](2026-12-18-maa-framework-design.md) · [实机验收手册](../manuals/maa-on-device-testing.md) · [界面设计](../ui/DESIGN.md)

## 接任务前先看这页

上一版公开基线为 `v0.2.0`，提交 `f5e9c9e`。开发根目录为 `G:\CodeX\HSR_BetterCurrencyWars`。旧版代码和旧包用作行为对照。实际游戏窗口及当前赛季的截图是输入证据。附件原图有 UID，只能在授权的本机工作区内使用。公开仓库只收获准公开的局部脱敏素材。

按 **A → B → C** 交付。A 没通过时，可以并行完成筛选规则、脱敏样本目录或界面组件验证，不能把后续页面的控制行为当作已验证。实机测试由一人独占窗口和输入。没有游戏窗口、真实下一页或足够的截图时，交付当前证据与阻塞位置即可。用户确认开发前，这份文档不构成自动派工。

## 代码落点

| 目录 | 所有权 |
| --- | --- |
| `automation/interface.json`、`automation/resource/pipeline/` | MaaFramework ProjectInterface V2、任务入口和节点。资源按入口、筛选、结算拆文件。 |
| `automation/resource/image/`、`automation/resource/model/ocr/` | 识别模板与固定版本的 OCR 资源。提交前确认可分发性及来源。 |
| `tools/maa-probe/` | A 阶段的诊断命令、依赖锁和使用说明。先用 MaaPiCli，只有诊断字段抓不全时才加 Python 探针。 |
| `src/CurrencyWars.Core/` | 无平台依赖的筛选、回合、设置与结果模型。沿用已有 `OpeningSettings`、`OpeningCatalog` 的语义。 |
| `src/CurrencyWars.App/` | 用户界面、词条库、配置迁移、运行端适配和 F8。自动化只经一个适配层进入 UI。 |
| `tests/CurrencyWars.Tests/`、`tests/fixtures/maa/` | 规则、流程回放、事件对照与脱敏样本。 |

目录为预计落点。先做最少的文件和依赖。一个阶段有独立提交或补丁，运行记录可单独回看。

## A · 入口单步

**输入**为当前赛季首页、手动点入后的真实页面、已打开的 StarRail 窗口。固定 MaaFramework 6.0.0 Windows x64。若用 Python，固定到同版 `MaaFw`，记录 Python 与 MaaPiCli 或调试宿主的实际版本。不要在同一试次同时换截图和输入方式。[MaaFramework 二进制](https://github.com/MaaXYZ/MaaFramework/releases/tag/v6.0.0) · [Python 绑定](https://pypi.org/project/MaaFw/6.0.0/)

| 步骤 | 开发任务 | 交付与验收 |
| --- | --- | --- |
| A1 | 枚举并绑定用户选中的 StarRail 客户区。捕获一帧，打印窗口、客户区尺寸、显示器和 DPI。 | 黑帧或遮挡有明确诊断。可见帧与玩家画面一致。 |
| A2 | 实现只读任务 `InspectEntrance`。入口区域同时验证页级锚点和按钮。返回原始 OCR 或模板命中框与点击点。 | 用反馈首页及真实下一页做正负用例。绘制标注，目视确认点位在按钮内。这个任务的输入次数始终为 0。 |
| A3 | 实现 `ProbeEnterOnce`。重新截图、确认同一窗口与几何、单击一次、轮询新帧。下一页用手动进入后的正样本验证。 | 单次调用提交输入最多一次。区分输入失败、仍停在入口、下一页未知、确认换页。保存动作前后帧和状态记录。 |
| A4 | 在基准环境连续三次验证入口转移，移动窗口后再验证一次。比较两种控制方式时，每次只变一个变量。 | 每次有环境、配置、前后页和实测结论。出现失败先按手册归因，暂缓接入批量重开。 |

**控制器试验起点**为前台可见窗口、`DXGI_DesktopDup_Window + Seize`。如果截图失败，保持输入不变，先比较 `FramePool`。若前台点位已对准而输入无响应，可在前台可见条件下对比普通 `SendMessage`。仅选实机通过的组合进入常规配置，禁止自动枚举或轮换后端点击。游戏持有焦点、窗口有效且未移动时才允许发送点击。[Win32 控制方式](https://github.com/MaaXYZ/MaaFramework/blob/v6.0.0/docs/zh_cn/2.4-%E6%8E%A7%E5%88%B6%E6%96%B9%E5%BC%8F%E8%AF%B4%E6%98%8E.md)

**诊断时序初值**。动作后预留 200 ms，再按约 250 ms 间隔识别新帧。入口单步活跃等待上限先用 8 秒，并在验收记录里保留实测耗时。暂停时冻结计时，恢复后必须新截图。同一次单步不自动补点。

**坐标约定**。记录原截图宽高、Maa 缩放后的识别尺寸与框、原始客户区点。控制器若接收缩放坐标，由 MaaFramework 完成缩放到原图的换算。屏幕绝对点仅作为需要时的诊断字段，禁止把它喂给相对坐标接口。窗口身份、原始客户区尺寸或映射改变后，当前帧作废。

## B · 串联刷取流程

B1 先把页面节点做成可单独调用的资源。下表的名称用于绑定日志和测试，各节点的锚点、ROI 和候选页从当前赛季样本确认。采集尚未完成的页面保持待验证。

| 页面 | 候选下一页 | 输入边界 |
| --- | --- | --- |
| `Entrance` | `ModeSelect`、实测允许的 `StartConfirm` | 单次已确认入口按钮。 |
| `ModeSelect`、`StartConfirm` | `StartConfirm`、`Modifiers` | 普通模式按钮、开始按钮分别确认。 |
| `Modifiers` | `InvestmentIntro`、`InvestmentChoices` | 读取实际词条后才进入投资。只筛词条且满足时原页停。 |
| `InvestmentIntro`、`InvestmentChoices` | `InvestmentChoices`、`Board` | 首次候选，命中停在选择页。未命中时才选已验证可退出的普通投资。 |
| `Board` | `AbandonConfirm` | 确认备战页后打开退出。 |
| `AbandonConfirm`、`Settlement` | `Settlement`、`Entrance` | 放弃结算只点一次。结算子页逐页识别后推进，入口确认后才允许重开。 |

B2 编写纯筛选规则和测试。识别层返回页面、识别框、名称、是否读清。策略接收名称、可信状态和设置快照，输出 `continue`、`matched`、`reroll` 或 `unknown`。排除命中优先，目标词条按任意或全部判定，投资目标按任意判定。两个类别都有目标时两者都要满足。空规则、互相冲突的目标和排除项、超范围轮数沿用现有表单校验。识别不确定应停留复读，不直接按未命中处理。

B3 接状态管理和诊断。运行状态为 `idle → binding → running ↔ paused → matched/stopped/failed`，还需处理次数用完。只有活动任务能提交输入，F8 或窗口关闭后拒绝提交新动作。暂停、拖移、失焦、重新绑定后用新帧确认当前阶段，识别不到真实页时停止并导出。上一轮确认回到首页且尚有轮数，才开始下一轮。

B4 跑下列场景。至少留一条真实的命中停页，以及一条真实的未命中回入口并开始下一轮。排除覆盖、投资缺失、卡片不全、未知弹窗和暂停可先用离线样本验证，再按实机手册补齐。

## C · 注入界面与发布候选

C1 选定一套已验证的运行时接法。型式 A 为 WPF + 经兼容验证的 C# 绑定。型式 B 为单一固定版本的 MaaFW 运行端，由 WPF 调用进程并消费事件。若选择 MXU，仍需验证词条补录、同步和诊断导出。只实现最后选定的一套。

C2 将开始、停止、绑定、只识别、入口单步接到界面。停止按钮和 F8 走同一个取消入口。多选和词条库延续 v0.2.0 语义，本机文件缺字段时填默认值。同步失败保留已用版本和手动补录。源数据示范词不能代替当前赛季验收。

C3 用同一包在第二台电脑验证解压、启动、绑定、一次入口单步和一条完整分支。Release 打包校验 native 运行时、OCR 资源及第三方声明，同时回归对应版本的回放样例。

## 事件和交付成果

日志至少能以 `runId / round / stage / actionId` 串起来。识别、输入结果、换页是三条事件。统一使用 UTF-8，时间用带时区的 ISO 8601。若走独立子进程，建议逐行 JSON 输出，同一版本的运行端和 UI 使用以下字段。事件的可选字段随阶段填充。

```json
{"schema":1,"runId":"probe-01","round":1,"stage":"Entrance","actionId":"enter-01","event":"page_confirmed","from":"Entrance","to":"ModeSelect","elapsedMs":640}
```

`recognized` 记录 `frameId`、`roi`、`box`、`pointClient`。 `input_result` 记录 `backend`、`accepted`、`error`。 `page_confirmed` 记录 `from`、`to`、`frameIdAfter`。 `paused` 与 `failed` 记录可读原因和诊断目录。截图、模板和日志保持可单独导出。失败不能被折叠成单一「等待标准博弈超时」。

交接回复包含任务编号、提交或补丁、可复现命令、覆盖的样本、实机环境及可审查的证据。测试注明属于规则、离线样本、模拟控制器或实机。阻塞时写清停在哪个节点、当时画面是什么、已排除了哪些输入或识别因素。审批前可用本文分派任务，A1 至 A4 的命令与参数应随探针一起落盘。
