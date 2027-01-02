# Lexarbor 贡献指南

请聚焦本次任务，除非明确要求破坏性变更，否则保持公开契约兼容。项目文档、Issue 和 PR 的标题与正文、评论、评审、讨论和提交说明均用中文。保留代码标识符、命令、协议字段、日志和引用原文。

## 提交 PR 前

1. 从最新的 `main` 创建分支。
2. 遵守[仓库目录规范](docs/development/RepositoryLayout.md)。
3. 禁止提交凭据、数据库、生成的前端产物、测试结果或本地配置。
4. 行为或运维契约变化时，同步更新测试和文档。

## 本地验证

按影响范围运行检查。跨模块变更须在请求合并前完成全部检查。后端测试通过 Testcontainers 启动临时 PostgreSQL 实例，需要 Docker，详见[测试数据库](docs/development/Testing.md#test-database)。

根据 [ADR-011](docs/adr/ADR-011-postgresql-only-storage.md)，仅支持 PostgreSQL。旧版安装通过 v0.2.0-rc.2 升级。旧文件仍存在时，保留启动阶段对导入是否完成的检查。

```bash
dotnet restore Lexarbor.sln
dotnet build Lexarbor.sln --configuration Release --no-restore
dotnet test --solution Lexarbor.sln --configuration Release --no-build  # requires Docker

cd frontend
npm ci
npm run test:types
npx playwright install chromium
npm run test:e2e
```

容器或持久化变更还须执行以下检查。

```bash
docker build -t lexarbor:ci .
bash .github/scripts/test-container.sh lexarbor:ci
```

## PR

- 说明问题、所选方案及部署和配置影响。
- 使用简明中文说明做了什么、结果如何、还剩什么，必要时解释术语。保留代码、路径、命令和专有名称的原文。
- PR 标题使用 Conventional Commits 类型前缀（`feat:`、`fix:`、`docs:`、`test:`、`refactor:`、`chore:`），例如 `fix: 修复词表导入校验`。

提交贡献即表示同意按本仓库的 [MIT 许可证](LICENSE)授权该贡献。
