# 文档索引

按「从这里开始」的顺序排列。

---

## 想快速了解项目

| 文档 | 内容 |
| --- | --- |
| [`../README.md`](../README.md) | **先读这个**：项目是什么、用的哪个 ROM、当前状态、如何复现 |
| [`../PLAN.md`](../PLAN.md) | **计划书**：阶段划分、里程碑、验收判据、禁区、待办 |

---

## 当前进展（2026-12-05）

| 文档 | 内容 |
| --- | --- |
| [`BREAKTHROUGH_SCREEN_VISIBLE_2026-12-05.md`](BREAKTHROUGH_SCREEN_VISIBLE_2026-12-05.md) | ★ **画面出现 16 色真实内容**的完整记录 |
| [`ROOTCAUSE_FINAL_MAPPING_MISMATCH_2026-12-05.md`](ROOTCAUSE_FINAL_MAPPING_MISMATCH_2026-12-05.md) | CPU/GPU 的 VRAM 物理映射一致性分析 |
| [`PORT_VS_ORIGINAL_FINAL_2026-12-05.md`](PORT_VS_ORIGINAL_FINAL_2026-12-05.md) | 原版 vs 端口逐寄存器对照（12 项） |
| [`BREAKTHROUGH_ROUND134_2026-12-05.md`](BREAKTHROUGH_ROUND134_2026-12-05.md) | 第 134 轮：亮度链路解决（白→黑） |
| [`BREAKTHROUGH_BRIGHTNESS_FIXED_2026-12-05.md`](BREAKTHROUGH_BRIGHTNESS_FIXED_2026-12-05.md) | 同上，另一份记录 |
| [`ROUND134_REPORT_2026-12-05.md`](ROUND134_REPORT_2026-12-05.md) | 第 134 轮报告 |
| [`ROUND135_TIMING_INSIGHT_2026-12-05.md`](ROUND135_TIMING_INSIGHT_2026-12-05.md) | ★ **时序真相**：VRAM 填充需 12–22 秒原版时间 |
| [`ROUND135_WATCHPOINT_BROKEN_2026-12-05.md`](ROUND135_WATCHPOINT_BROKEN_2026-12-05.md) | ★ melonDS watchpoint 不可用的发现 |

---

## 交接与状态

| 文档 | 内容 |
| --- | --- |
| [`RESUME_HERE.md`](RESUME_HERE.md) | 入口页：20 行看完就能接手 |
| [`HANDOVER.md`](HANDOVER.md) | 交接文档：现状、验收、已做的修复、不要再试的方向 |
| [`SESSION_SUMMARY.md`](SESSION_SUMMARY.md) | 某次会话的集中总结 |
| [`STATUS_FOR_AI.md`](STATUS_FOR_AI.md) | 给 AI 读的状态说明 |
| [`STATUS_FINAL_2026-11-22.md`](STATUS_FINAL_2026-11-22.md) | 阶段性结论 |
| [`PROGRESS_FOR_REVIEW.md`](PROGRESS_FOR_REVIEW.md) | 审查文档：事实链、已撤回结论、最强线索 |
| [`README.md`](README.md) | 原始工作区索引（1862 行，最全的目录说明） |
| [`HANDOFF_2026-11-23.md`](HANDOFF_2026-11-23.md) | 11 月 23 日的交接 |

---

## 深度分析（`analysis/`）

| 文档 | 内容 |
| --- | --- |
| [`analysis/PC_REPORT.md`](analysis/PC_REPORT.md) | **完整调试史**（2.4 MB）：每个地址、寄存器、被否定的假设及证据 |
| [`analysis/PROGRESS_2026-11-26.md`](analysis/PROGRESS_2026-11-26.md) | **主日志**（20 508 行，§1–§197） |
| [`analysis/ARCH_AUDIT_2026-11-24.md`](analysis/ARCH_AUDIT_2026-11-24.md) | 架构审计 |
| [`analysis/DESIGN_GUEST_SCHEDULER_2026-11-24.md`](analysis/DESIGN_GUEST_SCHEDULER_2026-11-24.md) | guest 调度器设计 |
| [`analysis/NDSRECOMP_NOTES.md`](analysis/NDSRECOMP_NOTES.md) | **换游戏可复用的经验**：压缩 ARM9 展开、xMAP、ARM/Thumb 陷阱 |
| [`analysis/RECOMP_ISSUE_DRAFT.md`](analysis/RECOMP_ISSUE_DRAFT.md) | 可直接提交给上游的技术说明 |

---

## Android 平台移植

| 文档 | 内容 |
| --- | --- |
| [`ANDROID_PORT_PLAN.md`](ANDROID_PORT_PLAN.md) | ★ **方案书**：仓库审计、.NET for Android 评估、BYOR 形态、依赖交叉编译清单、桌面专属 API 清单、渲染器移动端适配、**实施状态与未验证项** |
| [`BUILDING_ANDROID.md`](BUILDING_ANDROID.md) | **构建与部署**：环境要求、一键构建、手动分步、真机部署、`adb logcat` 排错 |

---

## 阅读建议

1. **只想了解项目** → `../README.md` + `../PLAN.md`
2. **想接着做** → `RESUME_HERE.md` → `../PLAN.md` 的待办清单
3. **想知道为什么这么判断** → `analysis/PC_REPORT.md`
4. **想换一个游戏做同样的事** → `analysis/NDSRECOMP_NOTES.md`

---

## 文档的真实性约定

本项目严格区分三类陈述：

| 标记 | 含义 |
| --- | --- |
| **实测事实** | 有运行输出、哈希、或原版对照证据 |
| **推断** | 基于事实的逻辑结论，但未直接验证 |
| **未知** | 明确标注还没查清 |

`analysis/PC_REPORT.md` 与 `PROGRESS_*.md` 中有多处**被推翻的旧结论**，
保留了推翻的依据——这是刻意为之，避免重复踩坑。
