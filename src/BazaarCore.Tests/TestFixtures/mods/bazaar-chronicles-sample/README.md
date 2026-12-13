# 大巴扎编年史：星港奇物志（`bazaar-chronicles-sample`）

> **官方风格原创示例 Mod 扩展包 & 社区 Mod 创作完整指南（零借壳原生独立架构）**  
> 遵循 `BazaarModKit` 标准化协议规范（见 [docs/MOD_AUTHORING_STANDARD.md](../../docs/MOD_AUTHORING_STANDARD.md)），纯 JSON 数据驱动 + 高清 PNG/JPEG 贴图，**零借壳（Zero-Shell）、零白块、零客户端崩溃、原生动态注入 `GameData.db.zip`**。

---

## 1. 本示例包内容一览

| 分类 | ID | 中文名 | 规格 / 定位 | 身份机制（零借壳原生独立卡） |
| :--- | :--- | :--- | :--- | :--- |
| **物品** | `starport_compass_blade` | 星港罗盘短刃 | Small · 青铜起 · 武器/工具/经济 | 自动派生独立 RFC 4122 UUIDv5（`Item/Small`） |
| **物品** | `aether_bulwark_lantern` | 以太壁垒提灯 | Medium · 白银起 · 护盾/加速/经济 | 自动派生独立 RFC 4122 UUIDv5（`Item/Medium`） |
| **物品** | `solar_kiln_furnace` | 日耀熔炉 | Medium · 青铜起 · 灼烧/充能核心 | 自动派生独立 RFC 4122 UUIDv5（`Item/Medium`） |
| **物品** | `starport_dreadnought_vault` | 星港无畏宝库舰 | Large · 黄金起 · 经济+武盾烧旗舰 | 自动派生独立 RFC 4122 UUIDv5（`Item/Large`） |
| **技能** | `starport_trade_charter` | 星港贸易特许状 | Skill · 白银起 · 经济转武器伤害 | 自动派生独立 RFC 4122 UUIDv5（`Skill/Medium`） |
| **技能** | `ember_tide_resonance` | 余烬潮汐共鸣 | Skill · 青铜起 · 灼烧与护盾互促 | 自动派生独立 RFC 4122 UUIDv5（`Skill/Medium`） |
| **奇遇链** | `event_smuggler_vessel` → `event_smuggler_vault` | 星港黑市走私船 → 黑市船舱密室 | 2 步联动事件链（奇物三选一 / 改装 / 技能 / 经济） | 2 个独立 `EventEncounter` + 6 个独立 `EncounterStep` UUIDv5 |
| **词条** | `mutator_starport_boom` / `mutator_ember_tempest` | 星港商潮 / 余烬风暴 | 2 条原创扩展肉鸽规则词条 | 纯规则配置 |

---

## 2. 标准目录结构规范

所有社区 Mod 统一放置于仓库或服务端运行目录的 `mods/<mod-id>/` 下（`<mod-id>` 仅允许小写字母、数字与连字符 `-`）：

```text
mods/bazaar-chronicles-sample/
├── mod.json                     # Mod 清单（ID、版本、加载顺序、幽灵池隔离声明）
├── cards/
│   └── custom_cards.json        # 自定义物品与技能定义（零借壳原生独立卡）
├── events/
│   └── custom_events.json       # 自定义奇遇事件与多步事件链定义
├── modes/
│   └── custom_mutators.json     # 自定义肉鸽词条/模式规则
├── localization/
│   └── zh-CN.json               # 简体中文本地化覆盖表
├── assets/
│   ├── art_manifest.json        # PNG 尺寸与 SHA-256 哈希清单
│   ├── starport_compass_blade.png
│   ├── aether_bulwark_lantern.png
│   ├── solar_kiln_furnace.png
│   ├── starport_dreadnought_vault.png
│   ├── starport_trade_charter.png
│   └── ember_tide_resonance.png
└── README.md
```

---

## 3. 创作安全铁律（零借壳防毒壳与防序列化崩溃）

1. **零借壳原生独立卡（禁止填写已废弃的 `baseVisualTemplateId`）**：
   - 服务端会通过 `StandaloneCardIdentity` 自动为每张自定义卡/技能/奇遇/步骤/野怪生成确定性 **RFC 4122 UUIDv5**，并绑定纯净中性 3D 画框载体（`CleanArtKeyRegistry`），实时动态合成进 `/GameData.db.zip` 下发给 PC 与安卓客户端；
   - 无需（也不应）向任何原版卡借壳，彻底杜绝底壳残余标签（如不可售/有毒隐藏标签）、残余光环/语音/任务与品阶框错位；
   - 必须准确填写：`customId`（带 `<mod-id>:` 命名空间前缀且不撞原版 ID）、`type`（`Item`/`Skill`/`EventEncounter`/`EncounterStep`/`CombatEncounter`/`PedestalEncounter`）、`size`（`Small`/`Medium`/`Large`）与 `startingTier`（`Bronze`/`Silver`/`Gold`/`Diamond`/`Legendary`）。
2. **自定义卡图贴图规范**：
   - 仅支持标准 `PNG` 或 `JPEG` 格式（严禁 WebP），单图体积 `<= 2 MB`，分辨率范围 `64~1024 px`；
   - 推荐尺寸：小型物品 `512×1024`、中型物品与技能 `512×512`、大型物品横图 `768×512`；
   - 通过 `python tools/gen_sample_mod_art.py` 可一键重新生成本示例包的全部 6 张鎏金卡图并校验 SHA-256。
3. **动态 Tooltip 占位符规范**：
   - 自定义卡牌的 Tooltip 请使用 `{attr.DamageAmount}`、`{attr.ShieldApplyAmount}`、`{attr.BurnApplyAmount}`、`{attr.Custom_0}` 等直接读取实例同步属性的模板，确保全品阶试渲染无 `"?"`。
4. **幽灵池安全隔离**：
   - 包含非标准平衡卡牌/词条的 Mod 对局请将 `affectsGhostPool` 设为 `false`（服务端会自动隔离至自定义幽灵池，不污染标准天梯镜像）。

---

## 4. 校验与本地测试步骤

1. **重新生成并校验卡图与 SHA-256**：
   ```powershell
   python tools/gen_sample_mod_art.py
   ```
2. **运行 10 道防 Bug 铁闸 + 50 场真实战斗体检**：
   - 启动 `BazaarServer`（或运行 `python tools/mod_sdk_cli.py validate <mod-dir> --strict --offline-sim`）时，`BazaarModKit` 会自动校验 `mod.json`、`cards/`、`events/`、`assets/` 的路径安全、PNG/JPEG 魔数与零借壳独立 UUIDv5 唯一性，并将独立 `TCard*`/`TMonster` 动态合成进 `/GameData.db.zip`，同步通过 `/api/mods/manifest` 与 `/api/mods/bundle` 向双端增量下发自定义贴图与动态文案。
3. **基于本示例创建你自己的 Mod**：
   - 复制整个 `bazaar-chronicles-sample/` 文件夹并重命名为 `mods/your-mod-id/`；
   - 修改 `mod.json` 中的 `id`、`displayNameZh` 与全部卡牌的 `customId` 前缀；
   - 替换 `assets/*.png` 为你的原创插画并更新 `sha256` 哈希，即可即插即用！
