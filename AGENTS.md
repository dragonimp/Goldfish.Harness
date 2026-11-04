# 仓库协作约定

## ACP Core 二进制边界（强制）

- `Goldfish.Acp` 的唯一源码位于 AgentFree；本仓库不得恢复或直接维护 `src/Goldfish.Acp`。
- `Goldfish.Harness.AcpHost` 只能引用 Orbit 的 `src/Orbit.Acp` 生成的 DLL，不得添加跨仓库或本仓库 ACP `ProjectReference`。
- 不保存 ACP 二进制快照；提交前必须运行 `scripts/verify-acp-binary.sh`，它会构建并校验 Orbit 的公共 DLL。

## GUID / UUID 身份一致性

- 所有 GUID / UUID 的类型、接口表示、数据库与驱动映射、导入和权限匹配遵循 [跨项目 GUID 公约](/Users/wengzhishan/Projects/GUID-STANDARD.md)。
- 不以默认字符串大小写比较替代 GUID 身份比较；SQLite 主外键与索引排序规则及写入格式须一致，必须验证大小写变体的查询、选择、保存、关联和权限隔离。
- 历史数据修复使用 Atlas 独立、带备份与不可变执行记录的迁移；不得在应用启动时批量改写，也不得规范化 Token、密钥或非 GUID 业务标识。
