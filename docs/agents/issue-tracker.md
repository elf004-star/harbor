# GitHub Issues

用 `gh` 在 `elf004-star/harbor` 管理工单和规格。每次会话首次创建工单前运行 `gh repo view --json nameWithOwner`。若目标不符，先向用户确认。

## 读写工单

- 发布工单或规格用 `gh issue create --title "标题" --body "正文"`。多行正文可用 `--body-file <文件>`。
- 获取指定工单用 `gh issue view <编号> --json number,title,body,labels,comments`。
- 列出待处理工单用 `gh issue list --state open --json number,title,body,labels,comments`，按需加 `--label` 或调整 `--state`。
- 按 `docs/agents/triage-labels.md` 选标签，用 `gh issue edit <编号> --add-label <标签>` 添加，用 `--remove-label` 移除。
- 用 `gh issue comment <编号> --body "说明"` 留言。关闭前先留言说明原因，再运行 `gh issue close <编号>`。

## 父子关系和阻塞依赖

- 创建子工单时加 `--parent <父编号>`。已有工单用 `gh issue edit <父编号> --add-sub-issue <子编号>` 关联。若无法关联，在子工单正文顶部写 `Part of #<父编号>`。
- 创建时加 `--blocked-by <编号>,<编号>`，或用 `gh issue edit <被阻塞编号> --add-blocked-by <阻塞项编号>`。若无法设置依赖，在正文顶部写 `Blocked by: #<编号>, #<编号>`。
- 用 `gh api repos/elf004-star/harbor/issues/<编号> --jq .issue_dependencies_summary.blocked_by` 查看未关闭的阻塞项数量。使用正文记录时逐项检查。所有阻塞项关闭后才能开始。

## Pull requests as a triage surface

**PRs as a request surface: no.**

默认只分诊工单。改为 `yes` 后，外部 PR 使用相同的标签和状态，通过 `gh pr` 查看、评论、打标签和关闭。工单与 PR 共享编号，类型不明时先用 `gh pr view <编号>` 核对。

## Wayfinding operations

- `/wayfinder` 用一个带 `wayfinder:map` 标签的工单记录 Notes、Decisions so far 和 Fog。子工单按类型使用 `wayfinder:research`、`wayfinder:prototype`、`wayfinder:grilling` 或 `wayfinder:task`。
- 按地图中的顺序选取首个未关闭、无人认领且无阻塞的子工单。无法使用子工单时，在地图正文中维护任务清单。
- 开工前用 `gh issue edit <编号> --add-assignee "@me"` 认领。完成后留言给出答案，关闭子工单，再将摘要和链接补到地图的 `## Decisions so far` 下。
