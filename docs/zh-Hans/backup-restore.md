---
layout: default
title: 备份与恢复
locale: zh-Hans
---

# 备份与恢复

Authagonal 提供两个用于备份和恢复 Azure Table Storage 数据的命令行工具。两者都是位于 `tools/` 目录中的 .NET 控制台应用，并且都只是 `Authagonal.Backup` NuGet 包的轻量封装。需要定时备份、多租户备份或非文件系统备份的宿主可以直接使用该库（参见[使用库](#using-the-library)）。

## 备份 {#backup}

```bash
dotnet run --project tools/Authagonal.Backup -- \
  --connection-string "DefaultEndpointsProtocol=https;..." \
  --output ./backups
```

### 选项 {#options}

| 选项 | 说明 |
|---|---|
| `--connection-string <conn>` | Azure Table Storage 连接字符串（或设置 `STORAGE_CONNECTION_STRING` 环境变量） |
| `--output <dir>` | 输出目录（默认：`./backups`） |
| `--incremental` | 只备份自上次备份以来发生变更的实体 |
| `--tables <t1,t2,...>` | 以逗号分隔的表列表（默认：所有 Authagonal 表） |
| `--prefix <prefix>` | 表名前缀（用于多租户存储） |
| `--gzip` | 使用 gzip 压缩备份文件（`.jsonl.gz`） |
| `--encryption-key <base64>` | 32 字节的 AES-256 密钥加密密钥。用于加密每个数据文件和 `_tombstones` 文件。请将其存放在备份目标**之外**。也会读取 `BACKUP_ENCRYPTION_KEY`（推荐使用该方式，见下文）。 |
| `--manifest-key <base64>` | 不少于 32 字节的 HMAC 密钥。用于对清单签名，使恢复时能够证明记录的哈希没有随文件一起被改写。请将其存放在备份目标**之外**。也会读取 `BACKUP_MANIFEST_KEY`（推荐使用该方式，见下文）。 |
| `--dry-run` | 显示将要备份的内容，但不写入 |

两个工具都会在连接任何东西之前检查整个命令行。遇到不认识的参数、缺少值的选项或无法读取的值（开关被赋予 `true` 或 `false` 以外的值、未知的 `--mode`）时，会报告该问题，工具以 `1` 退出。单独出现的开关表示 `true`；`--DryRun` 与 `--dry-run` 相同；开关和模式的名称与值忽略大小写；`--name=value` 与 `--name value` 同样有效；`--help` 列出各个选项。

### 输出格式 {#output-format}

每次备份都会创建一个带时间戳的目录：

```
backups/
  20260329-120000/          (full backup)
    Users.jsonl
    Clients.jsonl
    Grants.jsonl
    ...
    _manifest.json
  20260329-180000-incr/     (incremental, compressed)
    Users.jsonl.gz
    _tombstones.jsonl.gz
    _manifest.json
```

使用 `--prefix` 时，备份会在前缀下再嵌套一层：`backups/acmecorp/20260329-120000/`。
正是这一点避免了两个租户的全量备份在同一秒写入同一个 `--output` 目录时
发生冲突。备份 ID 本身仍是一个精度为一秒、不含前缀的裸
`yyyyMMdd-HHmmss[-incr]` 时间戳，因此如果没有这层嵌套，在同一秒内备份的两个前缀
会得到完全相同的 ID，从而落入完全相同的目录。要从中恢复，请将 `--input` 指向
嵌套后的目录（`--input backups/acmecorp/20260329-120000`）；不带前缀的运行不受
影响，仍保持上面所示的扁平布局。

每个 `.jsonl` 文件每行包含一个 JSON 对象（每个表实体一行）。使用 `--gzip` 时，文件压缩为 `.jsonl.gz`。`_manifest.json` 记录了备份 ID、时间戳、模式（`full` 或 `incremental`）、压缩方式、增量水位线、每个表的实体数量、墓碑记录数量、哪些表（如果有）是通过变更日志读取的（`ChangeLogTables`，为 null 表示全量扫描覆盖），以及用于完整性校验的 SHA-256 文件哈希。

增量备份还会写入一个 `_tombstones.jsonl(.gz)` 文件，记录自水位线以来的删除：每个被删除的行一行，包含 `Table`、`PartitionKey`、`RowKey` 和 `DeletedAt`。恢复时会重放这些记录，使已删除的行不会复活（参见[墓碑记录重放](#tombstone-replay)）。

实体值可以精确往返：每个备份的行都带有一个 `"@v"` 格式标记，并且对于每个 JSON 无法无歧义表示的列，都带有显式的 `"{column}@odata.type"` 注解（`Edm.Guid`、`Edm.DateTime`、`Edm.Binary`、`Edm.Int64`、`Edm.Double`），因此恢复时写回的是原始类型，而不是字符串化或重新推断的值。

### 完整性校验 {#integrity-verification}

每个备份清单都包含一个 `FileHashes` 字典，将文件名映射到其 SHA-256 哈希。恢复会在更改任何内容之前验证整个备份：范围内的每个文件（包括墓碑记录文件）都会先复制到临时文件，根据记录的哈希进行检查，解密、解压并逐行解析，然后从这些相同的副本写入行，因此被检查的字节就是被写入的字节。任一文件在上述任何一步失败、数据文件未列在清单中、或清单中列出的文件在存储中缺失，都会使恢复被拒绝，目标保持原样，错误消息会指出该文件的名称。`--dry-run` 执行相同的检查。在引入完整性哈希之前写入的备份（没有 `FileHashes`）无法验证，除非使用 `--allow-unverified`，否则会被拒绝。什么也没有捕获到的备份（每个表以及墓碑记录数量均为零）不写入任何文件，因此也没有哈希；不带该选项即可恢复它，而在其中发现的文件会因未列出而被拒绝。既没有清单也没有文件的备份 ID 会按“未找到”被拒绝，无论设置了哪些选项。清单为范围内的某个表记录了行、但该表没有数据文件的备份，在每种恢复模式下都会被拒绝，无论验证是开启还是关闭；可以用 `--tables` 恢复其他表，除非清单还为缺失的文件记录了哈希，此时只要验证处于开启状态，整个恢复都会被拒绝。合并和汇总同样拒绝这样的输入，并且也拒绝某个记录有行的表的数据文件中一行也没有的输入。清单记录了删除、却没有墓碑记录文件的备份，会在相同的情形下被拒绝，否则本应删除的行会保留下来；`--tables` 不能解除这一点。`RestoreOptions.ApplyTombstones = false` 会恢复它的行而不应用删除（`Authagonal.Restore` 没有对应的选项），除非清单为缺失的文件记录了哈希且验证处于开启状态。可以通过 `RestoreOptions.VerifyIntegrity`（默认 `true`）以编程方式禁用验证；即便如此，在更改任何内容之前，所有文件仍会全部读取并解析。

在触及第一个表之前，恢复将要写入的每个表名（包括 `--prefix`）都会按 Azure 的规则进行检查（3 到 63 个字母和数字，不能以数字开头，且不能是 `tables`），试运行时也一样。

随后按表集合的顺序逐个应用各个表（`Users` 在前），每个表的删除在其行之后应用。如果存储服务中途失败，错误会指出已完成的表、正在处理的表和尚未开始的表；修复原因后重新运行恢复。被服务拒绝的单个行（4xx 响应）计为一个错误，恢复继续进行。试运行无法预测拒绝，因此它的计数可能与实际运行不同：它把该行计为已恢复，并且如果该行是删除后又重新创建的，它会略去这次删除，而实际运行在新行被拒绝时会应用该删除。临时目录（`TMPDIR`）需要有足够空间同时容纳范围内所有文件的存储大小。这些副本保存的内容与归档相同（加密备份则为密文），恢复结束时会被删除；在 Linux 和 macOS 上（Windows 上则不然），创建时仅其所有者可读；在 Linux 和 macOS 上，它们打开期间在磁盘上没有名称，因此进程被杀死也不会遗留任何副本。

### 通过环境变量而不是命令行传递密钥 {#pass-the-keys-by-environment-variable-not-on-the-command-line}

两个工具都会读取 `BACKUP_ENCRYPTION_KEY` 和 `BACKUP_MANIFEST_KEY`，定时备份应当使用它们。

命令行标志会成为进程的命令行。在 Kubernetes 中，这意味着 CronJob 规约中会原样包含
base64 编码的 KEK 和 HMAC 密钥，因此任何在该命名空间中对 cronjob 或 pod 拥有 `get`/`list` 权限的人，都可以
用 `kubectl get cronjob -o yaml` 读到这两个密钥；这类主体的范围远大于 Secret 的持有者，而且这一权限
经常授予只读仪表板和 CI 服务账户。同样的值对节点上的任何进程都可见于
`/proc/<pid>/cmdline`，也会出现在拼装该命令的 shell 历史记录或 CI 日志中。`--connection-string` 正是出于这个原因
早已支持通过环境变量传入；而保护归档的两个密钥此前却没有。

```yaml
env:
  - name: BACKUP_ENCRYPTION_KEY
    valueFrom: { secretKeyRef: { name: authagonal-backup, key: encryption-key } }
  - name: BACKUP_MANIFEST_KEY
    valueFrom: { secretKeyRef: { name: authagonal-backup, key: manifest-key } }
```

如果两者都设置了，命令行标志仍然优先，因此交互式的一次性恢复无需任何改动。

哈希能确认归档与清单相符，但不能确认两者中的任何一个是真实的：清单与数据位于同一个目标上，因此能够改写 `Clients.jsonl.gz` 的人，也能改写记录其哈希的那一行。`--manifest-key` 弥补了这一点：备份时对清单计算 HMAC，恢复时进行验证，而密钥存放在备份写入方无法触及的地方。**恢复默认拒绝**：没有 `--manifest-key` 时，它会拒绝恢复而不仅仅是发出警告；`--allow-unauthenticated-manifest` 是针对清单签名功能出现之前写入的归档的显式例外选项。

清单会记录 `TablePrefix`、`Source` 和 `RequestedTables`，签名也涵盖它们。不认识这些属性的版本无法验证带有其中任意一个的已签名清单：请让使用清单密钥进行恢复或合并的一方先于执行备份的一方升级，或与之同时升级。早期版本签名的清单仍然可以验证。

### 增量备份 {#incremental-backups}

传入 `--incremental`，只备份自上次成功备份以来修改过的实体。该工具使用 Azure Table Storage 内置的 `Timestamp` 属性进行过滤，并在输出目录的 `.lastbackup` 文件中记录高水位线。

如果不存在 `.lastbackup` 文件，第一次增量运行会执行全量备份。

每个增量 `Timestamp` 过滤器在过滤前都会减去一个小的安全余量（`BackupDefaults.WatermarkSkewMargin`，5 分钟）。水位线来自调用方的时钟，而行时间戳由存储服务打上，因此如果不这样做，在时钟偏差范围内提交的变更会被本次以及之后的每次运行漏掉。重新读取这段余量，每次运行只会多出少量重复行，而恢复的 upsert 语义会对其去重。

### 默认表 {#default-tables}

备份工具默认包含所有 Authagonal 表（`BackupDefaults.Tables`）：

`Users`、`UserEmails`、`UserFirstNames`、`UserLastNames`、`UserLogins`、`UserExternalIds`、`UserEmailDomains`、`UserEmailLocalPrefixes`、`UserOrganizations`、`Clients`、`Grants`、`GrantsBySubject`、`GrantsByExpiry`、`SigningKeys`、`SsoDomains`、`SamlProviders`、`OidcProviders`、`UpstreamRefreshTokens`、`UserProvisions`、`OwedCompensations`、`MfaCredentials`、`MfaChallenges`、`MfaWebAuthnIndex`、`ScimTokens`、`ScimGroups`、`ScimGroupExternalIds`、`ScimGroupRoleMappings`、`Roles`、`UserRoles`、`Scopes`、`BrandingSets`、`AgentProfiles`、`ProvisioningApps`、`Organizations`、`OrganizationSlugs`、`OrganizationMembers`、`UserMemberships`、`OrganizationEvents`

`OwedCompensations` 保存着一次失败的[预配](provisioning#compensating-deletes-and-owed-deletes)事务仍欠下游应用的补偿删除。

`AgentProfiles`、`UserRoles` 和 `UpstreamRefreshTokens` 是有意纳入的：没有它们，恢复后的部署会在不知不觉中比备份时的部署更弱（智能体客户端失去其权限上限和同意检查，角色虽有定义却没有任何人持有，上游刷新令牌全部消失）。

临时表（`SamlReplayCache`、`OidcStateStore`、`RevokedTokens`）默认不纳入，因为其条目受令牌生命周期约束；如有需要，可通过 `--tables` 显式包含。`Tombstones` 变更日志表由备份引擎单独处理，不应列出。

### 签名密钥默认不纳入 {#signing-keys-are-excluded-by-default}

`SigningKeys` 表在默认表列表中，但**默认会从备份中过滤掉**（`BackupOptions.IncludeSigningKeys`，默认 `false`；命令行工具从不启用它）。对于使用本地（存储在表中的）密钥来源的宿主，此表保存的是 JWT 签名**私钥**，将其写入明文备份文件，会让任何能读取备份的人伪造令牌。这适用于**每一个**宿主：JWT 签名不会委托给 Vault Transit，因此不存在 `SigningKeys` 表不保存私钥的配置。

> ⚠️ 只有当备份目标本身启用了静态加密并有访问控制时，才通过 `BackupOptions.IncludeSigningKeys` 选择纳入。备份的其余部分也是如此：使用默认的**明文**密钥提供程序时，备份中还会以明文形式包含上游 OIDC 客户端密钥和 TOTP / MFA 种子。参见[配置 → 密钥提供程序](configuration#secret-provider)。

### `--tables` 指定的是备份集合中的表
{: id="--tables-names-tables-from-the-backup-set"}

只能指定已声明表集合（`BackupDefaults.Tables`，或下文的 `KnownTables`）中的表。集合之外的表会被预先拒绝，而不是
生成一个恢复时会被拒绝的归档。恢复的允许列表正是同一个集合，因此指定了
其他表的归档可以被写入、计算哈希并签名，却永远无法恢复。临时表（已撤销令牌
条目、限流计数器）是有意排除的：它们会自行过期，恢复过时的行
没有任何意义。

## 恢复 {#restore}

**向正在运行的部署执行恢复时，请关闭注册。**邮箱索引和用户配置文件是从不同的表恢复的。如果新用户的地址在索引中指向一个没有配置文件的用户，新用户会接管该地址，因此用户尚未恢复的地址可以被注册。在恢复完成之前，请在服务器前端阻止 `POST /api/auth/register`，并暂停其他会创建用户的途径（SCIM 预配、通过身份提供方的首次登录、管理 API）。

```bash
dotnet run --project tools/Authagonal.Restore -- \
  --connection-string "DefaultEndpointsProtocol=https;..." \
  --input ./backups/20260329-120000
```

### 选项 {#options-1}

| 选项 | 说明 |
|---|---|
| `--connection-string <conn>` | Azure Table Storage 连接字符串（或设置 `STORAGE_CONNECTION_STRING` 环境变量） |
| `--input <dir>` | 要从中恢复的备份目录 |
| `--mode <mode>` | 恢复模式：`upsert`（默认）、`merge` 或 `clean` |
| `--tables <t1,t2,...>` | 以逗号分隔的要恢复的表列表（默认：备份中所有 `.jsonl`/`.jsonl.gz` 文件） |
| `--prefix <prefix>` | 表名前缀（用于多租户存储） |
| `--clean-env <env>` | 与 `--mode clean` 一起使用时，只清除该环境的行（PartitionKey 前缀为 `<env>|`） |
| `--allow-clean-from-incremental` | 允许对增量备份使用 `--mode clean` |
| `--allow-clean-all-envs` | 允许在不带 `--clean-env` 的情况下使用 `--mode clean`，即清空整个表 |
| `--encryption-key <base64>` | 写入备份时所用的 32 字节密钥加密密钥。加密的归档必须提供。也会读取 `BACKUP_ENCRYPTION_KEY`。 |
| `--manifest-key <base64>` | 对备份签名时所用的 HMAC 密钥。除非使用 `--allow-unauthenticated-manifest`，否则**必须**提供。也会读取 `BACKUP_MANIFEST_KEY`。 |
| `--allow-unauthenticated-manifest` | 在没有 `--manifest-key` 的情况下恢复，接受只能检测损坏、无法检测篡改的哈希 |
| `--allow-unencrypted` | 与 `--encryption-key` 一起使用时，接受未加密的备份，或在不带 `--manifest-key` 的情况下恢复较旧的加密备份中的明文 `_tombstones` 文件（参见[墓碑记录重放](#tombstone-replay)）。绝不接受加密备份中的明文数据文件 |
| `--allow-unverified` | 恢复清单中完全没有文件哈希的备份 |
| `--dry-run` | 显示将要恢复和清除的内容，但不写入也不删除 |

### 恢复模式 {#restore-modes}

| 模式 | 行为 |
|---|---|
| `upsert` | 插入或替换每个实体。现有数据会被覆盖。 |
| `merge` | 插入或合并。保留备份中没有的现有属性，但备份记录为删除后又重新创建的行除外，这样的行会被整行替换：仅存在于目标上的列会丢失。 |
| `clean` | 删除备份所捕获的每个表中的所有现有数据，然后恢复。 |

gzip 压缩的备份文件（`.jsonl.gz`）会被自动检测并解压，无需额外的标志。

恢复也会使[组织事件](organizations#organization-events)的版本与其余数据一起回退，因此这些事件的每个消费方都必须丢弃已应用版本的记录，并[重新读取当前状态](organizations#applying-events-in-a-consumer)，然后再应用后续事件。

clean 恢复会清除清单列出的每个表（包括备份时为空、因而没有数据文件的表），以及备份中存有数据文件的每个表；`--tables` 限定清除哪些表。除非设置了 `RestoreOptions.IncludeSigningKeys`，否则不会动 `SigningKeys`。清单未列出且备份中没有其数据文件的表保持不动：由较新版本添加的表、用 `--tables` 排除在备份之外的表，或备份创建时尚不存在的表。已列出但不在本次恢复的表集合（`KnownTables`）中、且没有数据文件的表同样保持不动，并给出警告；有数据文件的这类表会使整个恢复被拒绝，`--tables` 不能解除这一点。使用 `--allow-clean-from-incremental` 恢复增量备份时，只清除它有数据的表。被清除的表会打印出来（`RestoreResult.CleanedTables`）；使用 `--dry-run` 时则以 `Would clean` 打印，且不会触及任何内容。

### 墓碑记录重放 {#tombstone-replay}

恢复会应用备份的 `_tombstones` 文件，每个表的删除在其行之后应用：从恢复后的表中删除每个记录的键（`RestoreOptions.ApplyTombstones`，默认 `true`）。增量备份中的删除与其中的 upsert 一样，都是其状态的一部分；如果跳过它们，在恢复“全量加增量”序列时，已删除的行就会复活，包括那些依据 GDPR 抹除的行。在备份之前被删除后又重新创建的键，会同时出现在数据文件和墓碑记录文件中；恢复会按汇总所应用的同一时间戳规则保留它（参见[汇总](#rollups)）。该规则比较的是该备份数据文件中记录的行时间戳，因此需要该键所在的表包含在备份中。大多数存储在执行删除之前才记录删除日志。在这两步之间被更新、并在被删除之前被备份读到的行，其时间戳晚于删除，因此会被视为重新创建而恢复，尽管源中已经没有它。恢复下一个增量备份通常会移除它。当存储同时记录写入日志时则未必（参见[由变更日志驱动的增量备份](#change-log-driven-incrementals)），因为该更新的条目可能在变更日志中替换掉删除的条目；而对链做汇总会一直保留该行，直到下一次全量备份。恢复在运行期间将已删除的键保存在内存中，每一百万个键约占 220 MB。全量备份不带墓碑记录文件。在恢复一个全量备份及其后续增量备份时，请按从旧到新的顺序应用，使后面的重新创建发生在前面的删除之后。墓碑记录文件的哈希与数据文件一样，会根据清单进行验证，并且在加密备份中它也像数据文件一样被加密。

早期版本以明文写入加密增量备份的墓碑记录文件。这样的文件在与清单中的哈希一致、且清单已通过认证（提供了 `ManifestKey` 且其 MAC 校验通过）时会被接受，并作为警告报告（`RestoreOptions.OnWarning`、`MergeService.OnWarning`、`RollupService.OnWarning`；未设置时输出到标准错误）。没有经过认证的清单，哈希什么也证明不了，因为能写入备份目标的人可以同时改写两者。此时恢复会在更改任何内容之前拒绝，除非设置了 `RestoreOptions.AllowUnencrypted`（`--allow-unencrypted`），在这种情况下它会应用该文件并发出警告。该选项同样会接受完全未加密的备份，因此只应对你确知是旧版本的备份设置它。合并或 rollup 的 `AllowUnencrypted` 只用于完全未加密的输入，不适用于此文件：请提供清单密钥，或创建新的全量备份。加密备份中的数据文件绝不会以明文形式被接受。

### 精确的类型往返 {#exact-type-round-trip}

带有 `"@v"` 格式标记写入的行携带显式的 EDM 类型注解，因此恢复时会重建与原始完全相同的列类型（`Int64`、`Guid`、`Binary`、`DateTime`、`Double`）；没有注解的字符串按字符串恢复。没有该标记的旧版备份文件会退回到基于形态的推断，保留这种推断只是为了让旧备份仍可恢复（推断可能会把形似 GUID 或形似日期的字符串列识别成错误的类型）。

### 退出码 {#exit-codes}

| 代码 | 含义 |
|---|---|
| `0` | 成功 |
| `1` | 错误（缺少参数、输入无效） |
| `2` | 部分成功（部分实体出错） |

### 拥有自己的表的宿主：`KnownTables` {#a-host-with-its-own-tables-knowntables}

`BackupOptions.KnownTables` 和 `RestoreOptions.KnownTables`（两者都是 `string[]?`，为 null 表示 `BackupDefaults.Tables`）声明了你的部署的归档可以合法指定的表集合。如果宿主在 Authagonal 的数据旁边存放了自己的数据，并把两者作为一个归档一起备份，就需要设置它；否则，每个指定了这些表的备份都会被预先拒绝（`BackupService.cs:48`），每次恢复也都会拒绝该归档（`RestoreService.cs:17,167`）。

- 由宿主预先声明该集合。它绝不是从归档中推导出来的，这正是关键所在：归档无权决定恢复会写入哪些表。
- 向两个选项传入**相同**的集合。用更宽集合创建的备份，只能通过声明了同一集合的恢复来还原。

### 恢复全量备份及其增量备份 {#restoring-a-full-backup-and-its-incrementals}

一次恢复运行只处理一个备份。多次单独运行的顺序由你负责：先恢复全量备份，再按从旧到新的顺序恢复其后的每个增量备份。恢复无法判断某次运行被遗漏、重复或顺序颠倒，也没有任何办法能判断最后一个增量备份缺失。若要让链得到检查，请先将其合并，再恢复合并后的备份（参见[合并会检查什么](#what-a-merge-checks)）。不过，当清单所写的 ID 与读取它时所用的 ID 不同时（例如复制或重命名过的备份目录），恢复会发出警告（`RestoreOptions.OnWarning`；未设置时输出到标准错误），但不会仅因此拒绝它。还原工具从 `--input` 的最后一部分取得 ID，因此经由 `latest` 之类的链接，或以其他名称挂载的卷，即使备份完好无损也会出现该警告。

## 使用库 {#using-the-library}

`Authagonal.Backup` NuGet 包以编程方式公开了相同的操作，供后台服务或自定义编排使用：

| 类型 | 用途 |
|---|---|
| `BackupService` | 针对 `TableServiceClient` 运行全量或增量备份，写入 `IBackupTarget` |
| `RestoreService` | 验证哈希，并将备份写回 Table Storage |
| `MergeService` | 将一个全量备份及其增量备份（以及它们的墓碑记录）以流的方式合并为一个当前状态视图 |
| `RollupService` | 将增量备份折叠为一个新的全量备份，可选择删除输入 |
| `BackupOptions` / `RestoreOptions` | 每次运行的配置 |
| `BackupDefaults` | 默认表列表和变更日志预设 |
| `IBackupSource` / `IBackupTarget` | 存储抽象；`FileSystemBackupSource` / `FileSystemBackupTarget` 是内置实现。实现 `IBackupTarget` 即可写入 Blob 存储或其他位置。 |

```csharp
var serviceClient = new TableServiceClient(connectionString);
var target = new FileSystemBackupTarget("./backups");
var options = new BackupOptions { Incremental = true, Gzip = true };
var manifest = await new BackupService(serviceClient, target, options).RunAsync(ct);
```

### 由变更日志驱动的增量备份 {#change-log-driven-incrementals}

Azure Table Storage 只对 `PartitionKey` 和 `RowKey` 建立索引，因此按 `Timestamp` 过滤的增量备份仍然是对每个表的全量扫描。为避免这种情况，Authagonal 的存储会通过 `IChangeWriter` 扩展点（`Authagonal.Core`）把每次变更记录到变更日志中，其 Azure 实现为 `TableChangeWriter`（`Authagonal.AzureProvider`）。它是一个物理表，名称仍为 `Tombstones`：PK = 逻辑表名，RK = `"{pk}|{rk}"`，`Op` 列为 `"U"`（upsert）或 `"D"`（删除），另有权威的 `OrigPK`/`OrigRK` 列（原始 PartitionKey 中如果含有 `|`，拆分复合 RowKey 就会产生歧义，因此备份读取器以这两列为准，只有对旧行才退回到拆分方式）。每个键只保留一行（upsert-replace），因此备份窗口内的最后一次操作生效。

启用变更日志路径后，增量备份会枚举某个表自水位线以来 `Op = "U"` 的变更日志条目，并逐一点读对应的现存行，而不是扫描整个表。该功能是**可选启用的，默认关闭**：`BackupOptions.ChangeLoggedTables` 为 null 或空时，所有表都保持在扫描路径上，因此该机制在被有意开启之前不会生效（这样部署就不会悄无声息地漏掉由未接入捕获的旧代码修改的行）。两个预设：

| 预设 | 内容 |
|---|---|
| `BackupDefaults.ChangeLoggedTables` | 写入已被变更日志完整捕获的表：`UserEmails`、`UserFirstNames`、`UserLastNames`、`UserLogins`、`UserExternalIds`、`UserEmailDomains`、`UserEmailLocalPrefixes`、`UserOrganizations`、`ScimGroupRoleMappings`、`ProvisioningApps`、`OwedCompensations`、`Organizations`、`OrganizationSlugs`、`OrganizationMembers`、`UserMemberships` |
| `BackupDefaults.ChangeLoggedTablesWithUsers` | 同一集合外加 `Users`。Users 表中登录状态的写入有意不被捕获（热路径，价值低），因此该预设**只有在同时运行下文的全量扫描兜底时才是安全的** |

清单的 `ChangeLogTables` 属性列出了本次运行中哪些表是通过变更日志读取的；为 null 或空表示本次运行具有全量扫描覆盖（全量备份、普通的扫描式增量备份，或兜底扫描）。

### 全量扫描兜底 {#full-scan-backstop}

由于变更日志捕获可能会漏掉写入（登录状态字段、不经过存储的写入方、部署期间仍在运行未接入捕获的旧代码的 Pod），请将变更日志增量备份与定期的全量重新扫描搭配使用。将 `BackupOptions.WatermarkOverride` 设置为上一次全覆盖扫描的时间戳，并在该次运行中不设置 `ChangeLoggedTables`：这样增量备份就会在自那次扫描以来的整个窗口内按 `Timestamp` 过滤，捕获变更日志从未记录到的任何内容。每天一次兜底扫描配合每小时一次的变更日志增量备份是合理的节奏。删除是唯一一类无法自我修复的变更（扫描现存行看不到已经消失的行），这就是为什么存储会在删除数据行**之前**写入删除墓碑记录。

**兜底扫描不能代替在它之前创建的增量备份。** 变更日志清理之后，无论是就删除还是就登录状态而言，都不要把其中任何一个从链中去掉。兜底扫描读取的是运行时现存的行，因此对于更早的删除，它只包含变更日志条目仍在的那些；对于更早的登录状态，只包含自其水位线以来写入的部分。当兜底扫描回溯得足够远时，即使没有它之前的增量备份，合并也会接受，而在清理之前已删除的行会重新出现。

所有增量过滤器（包括兜底扫描）都会从水位线中减去 `BackupDefaults.WatermarkSkewMargin`（5 分钟）；在备份后清理变更日志的调用方必须以相同的余量限定清理范围，否则会删除下一次运行仍然需要的行。

### 汇总 {#rollups}

`RollupService.RollupAsync` 将一个全量备份及其增量备份合并为一个新的全量备份；`RollupAndCleanAsync` 还会在之后删除输入。可选的 `newBackupId` 参数为结果命名（为 null 时生成时间戳 ID）；专门保留的快照（例如每周汇总）必须在此传入其 ID，因为基于 ID 的保留策略列出的是物理备份 ID，而不是清单。

如果传给汇总的备份 ID 既没有清单也没有文件（无论全量还是增量），它会在写入或删除任何内容之前按“未找到”被拒绝。把增量备份当作全量备份传给汇总时，会以同样的方式被拒绝。

与恢复一样，汇总会在写入任何内容之前拒绝清单未列出的文件。对于数据文件，这适用于清单记录了文件哈希、记录的是什么也没捕获到的备份、或经 `manifestKey` 验证过的情形；对于 `_tombstones` 文件，仅在提供 `manifestKey` 时适用：较旧的增量备份没有为它记录哈希。数据文件指的是恢复视为数据文件的文件，即任何不以 `_` 开头、且扩展名之前有名称的文件，因此多出来的 `README.md` 或 `Users.jsonl.bak` 会被拒绝。没有哈希且没有 `manifestKey` 的备份可以包含未列出的数据文件，但每个文件都必须命名为备份集合或某个源清单中的表的 `{table}.jsonl` 或 `{table}.jsonl.gz`。当同一个表两者都存在时，汇总只读取 `.jsonl.gz`。

合并期间以及恢复增量备份时，墓碑记录按时间戳顺序应用：只有当行的 `Timestamp` 不晚于墓碑记录的 `DeletedAt` 时，删除才会移除已捕获的行（时间戳相等时删除）。在窗口早期被删除、之后又被重新创建的键，既有墓碑记录又有现存的捕获，重新创建的行会在汇总后保留下来。没有 `DeletedAt` 的旧版墓碑记录会无条件删除。

### 合并会检查什么 {#what-a-merge-checks}

`MergeService` 和 `RollupService` 接收一个全量备份，然后是它的增量备份。在写入任何内容之前，它们会检查清单：

- 每个输入都有清单，清单所写的 ID 与读取它时使用的 ID 一致，且没有 ID 被列出两次；
- 第一个输入是全量备份，其后的每个输入都是增量备份；
- 在清单记录了表名前缀的情况下，所有输入都是用同一个表名前缀创建的。早期版本写入的归档没有记录：对于这类归档，当增量备份在 `ParentBackupId` 中写的是不同的全量备份时，合并会发出警告；
- 在清单有记录的情况下，所有输入都是从同一个存储账户、以同一个地址读取的（`Source`，即账户终结点与表名前缀的摘要；合并得到的备份沿用其全量备份的值）。协议、默认端口、字母大小写和 SAS 令牌不影响结果。账户已迁移，或现在通过另一个地址访问时，需要新建一个全量备份；
- 每个增量备份都涵盖全量备份所列出的每一张表，以及它之前的任一增量备份中含有其数据行的每一张表。用范围更窄的 `Tables` 创建的增量备份对其他表的变更没有任何说明。此后从存储中删除的表同样会缺失，因为运行会略过不存在的表：请创建新的全量备份。由变更日志跟踪的表（参见[由变更日志驱动的增量备份](#change-log-driven-incrementals)）则不同：增量备份仍会以零行列出已删除的表，因此不会被拒绝。在两次备份之间删除后又重新创建的表同样不会被拒绝。这两种情况下旧行都会留在合并结果中：请创建新的全量备份；
- 任何增量备份都没有被要求读取全量备份未被要求读取的表，也没有少要求读取全量备份被要求读取的表。每次运行都把交给它的列表记录在 `RequestedTables` 中，无论各表是否存在，且仅当开启 `IncludeSigningKeys` 时才包含 `SigningKeys`。全量备份里没有未向它要求过的表的任何内容，因此在增量备份的变更开始之前就已存在的行会丢失。被要求读取的表更少的增量备份同样会被拒绝，因为它可能顶替本链中缺失的增量备份。这并不意味着它属于另一条链：`IncludeSigningKeys` 不在水位线作用域内，因此关闭它之后，下一个增量备份会沿用同一水位线。请创建新的全量备份；只有当这样的增量备份属于另一条拥有自己全量备份的链时，才把它从列表中去掉。否则，下一个增量备份会从它的水位线开始：如果下一个增量备份在列表中，合并会因缺口而拒绝它；如果没有下一个，清单中没有任何内容能表明缺少了变更。仅在 `IncludeSigningKeys` 上有区别的计划任务共享同一水位线，因此请将它们放在不同的目录中。两者都被要求读取、且在全量备份之后才创建的表可以通过；
- 任何输入所列出的表，都不能与它之前某个输入中的表仅在字母大小写上不同（如 `Users` 之后出现 `users`）：合并会把它们当作两张表，记录在其中一个名称下的删除可能到不了另一个名称下保存的行。请新建一个全量备份，并让每次运行时 `--tables` 中的写法保持一致；
- 增量备份按 `BackupTimestamp` 从旧到新列出；
- 每个增量备份都记录一个 `Watermark`（即其变更向前追溯到何时），且中间没有缺漏：它不晚于前一个备份的 `BackupTimestamp`（早于它是正常的，例如兜底扫描）；
- 第一个增量备份的创建时间不早于全量备份所含数据的时间，且与之之间不留缺口。

`ParentBackupId` 不同并不会被拒绝，因为汇总不会改变之后的增量备份所写的值，而且在全量备份运行期间启动的增量备份，写的是它之前的那个全量备份。早期版本创建的备份没有记录 `Source`，也不参与比较，因此由这类备份组成的链与取自另一个存储账户、前缀相同的链无法区分：请将它们保存在不同的存储中，并使用不同的清单密钥。缺失最后一个增量备份是无法检测到的。

顺序和缺口检查比较的是每个备份覆盖的时间段，而不是它读取了什么。当两次运行重叠，或某次运行在写出清单之后失败时，两个备份可能覆盖同一段时间，丢失其中一个可能不会被发现。如果丢失的那个是该时间段内对 `Users` 的唯一一次全量扫描，而另一个是从变更日志读取 `Users` 的，那么当时写入的登录状态（变更日志方式的运行不包含它，见[全量扫描兜底](#full-scan-backstop)）就会缺失且没有任何警告。不要让同一条链的运行相互重叠，并让每个调度使用自己的目录或表前缀。

当全量备份记录了 `RequestedTables` 时，表集合发生变化之后创建的增量备份无法合并到它上面：升级向默认集合中添加了表之后，在 `Tables` 中添加或删除了表之后，或开启、关闭 `IncludeSigningKeys` 之后。请创建新的全量备份。使用文件系统目标时，若给出一个此前从未在该处运行过的 `Tables` 列表，通常会自行开始一个新的全量备份，因为水位线按表前缀和列表分别保存。但如果目录中有不带作用域的 `.lastbackup`（由既没有表前缀也没有列表的运行写入），情况则不同：没有自己水位线的运行会回退使用它，无论宿主是否有表前缀，并创建增量备份。表比其全量备份少的增量备份则来自以下情况：关闭 `IncludeSigningKeys`；一直运行默认集合的宿主在上述回退生效时又给出 `Tables` 列表；某个表从默认集合中移除；目标忽略水位线作用域；或使用了 `WatermarkOverride`。早期版本创建的全量备份没有记录列表：合并到它上面时，表更多的增量备份会在发出警告后合并，而缺少全量备份所列某张表的增量备份仍会被拒绝。当增量备份读取了它所跟随的全量备份未被要求读取的表，或没有读取该全量备份被要求读取的表（若该全量备份没有记录列表，则指它包含的表）时，只要能读到该全量备份的清单（通过 `ChainSource`，或在目标同时也是来源时通过目标），`BackupService` 就会通过 `OnWarning` 发出警告，以便在合并拒绝这两者之前创建新的全量备份。备份工具会这样做。当 rollup 已删除该全量备份时，只有在现有的全量备份中没有任何一个匹配时才发出警告；参与比较的是表前缀和存储账户都相同的备份，以及按早期版本的写法两者都没有记录的备份。只有当某个全量备份记录的表前缀和存储账户与本次运行一致时，警告才会指出它的名称。目录中可能还有其他主机的备份，因此对其他任何全量备份，警告不给出名称，并说明原因。带列表的全量备份，若被要求读取的表相同即为匹配。不带列表的备份，若不包含增量备份不读取的任何内容，且其数据的结束时间不早于父备份的创建时间，即为匹配。这样的备份也可能是早期版本遗留的另一条链的备份，此时不会发出任何提示，尽管合并会拒绝该增量备份与它自己的全量备份。

合并或 rollup 生成的备份记录的是其全量备份的 `RequestedTables`，而不是向各增量备份要求过的内容。早期版本创建的备份不记录该列表；链中只要有任一输入缺少它，合并时就会发出警告。全量备份记录了它时，每个增量备份仍会被检查是否多出表，依据其自身的列表，否则依据它列出的表；只有增量备份自身记录了列表时，才检查是否少了表。全量备份没有记录时，不会以此为由拒绝任何内容，因为它未列出的表可能只是当时还不存在。合并或汇总发出过的警告不会记录在其结果中：创建时发出过警告的汇总备份，之后单独合并或恢复时不会再提示任何内容，因此请在创建时查看它的警告。

只有全量备份列出的表，其 `Watermark` 才是确定的。对于在全量备份之后才首次出现的表，一个未被要求读取它的增量备份可能顶替一个缺失的、被要求读取过它的增量备份；只有当全量备份和增量备份都记录了列表时，对要求读取的表的比较才能杜绝这一点。

有两类输入会被拒绝，可以从列表中去掉。没有清单的备份是未完成的备份：清单最后才写入，水位线只在清单写入之后才移动，因此下一个增量备份会涵盖同一窗口。根据存储中的 ID 来构建列表的宿主必须跳过它们，否则之后的每次汇总都会被拒绝。另一类是这样的增量备份：它在列表中排在某个全量备份之后，却是在该全量备份之前不久启动的；该全量备份和下一个增量备份包含了它的全部内容。ID 精确到秒，且全量备份排在前面，因此当两者被安排在同一时刻时就会出现这种情况。这不适用于汇总备份：因早于汇总备份的数据而被拒绝的增量备份，可能包含该汇总备份所缺少的变更。

在两个增量备份之间创建的全量备份会移动水位线，因此链无法越过它：该全量备份之前的最后一个增量备份与该全量备份本身之间发生的变更，不在任何增量备份中。下一次合并请从较新的全量备份开始。

经合并或汇总得到的备份会在 `Watermark` 中记录其数据截止到何时。早期版本生成的汇总备份没有记录：这样的备份被视为包含截至其写入时刻的数据，因此在此之前创建的增量备份会被拒绝，而在该汇总的最后一个输入与该时刻之间缺失的增量备份不会被发现。

对于你已手工核对过的链，`AllowUncheckedChain`（两个服务都有，默认关闭）只保留上述第一项检查以及对“把增量备份当作全量备份传入”的拒绝，并在每次使用时通过 `OnWarning` 报告。这会免除对输入模式、表名前缀、`Source`、所涵盖和要求读取的表、表名的字母大小写、顺序和缺漏的检查。它不会免除对未加密输入的拒绝。

检查的可靠程度取决于清单本身。请传入清单密钥（`manifestKey`；`MergeToCallbackAsync` 有一个接收它的重载），让每个清单先经过认证；没有密钥时，读到什么清单就按什么清单处理。

提供了 `encryptionKey` 时，每个输入都必须是加密的。清单中没有记录内容密钥的输入会在写入或删除任何内容之前被拒绝，与恢复时的处理相同。对于早于备份加密功能的归档，请设置 `AllowUnencrypted`（两个服务都有，默认关闭）：每个这样的输入都会通过 `OnWarning` 报告，写出的内容是加密的。输入中包含启用加密之前备份的汇总需要此设置。

合并或汇总不会覆盖自己的输入：与某个输入的 ID 相同（不区分大小写）的输出 ID 会在写入任何内容之前被拒绝，无论它是作为 `newBackupId` 传入的，还是根据时间生成的（`RollupService` 会等到下一秒，而不会生成某个输入的 ID）。输出 ID 下已经存在且不是输入的备份，仍然会被覆盖：同名文件会被替换，其他文件则原样保留，但不会列在新清单中。

`RollupAndCleanAsync` 只有在读回新备份并与其清单核对之后才会删除输入：核对文件哈希、确认没有未列出的数据文件或墓碑记录文件，并在提供了清单密钥时校验 MAC。读取通过源进行；如果目标是另一个存储，请将 `RollupService.VerifySource` 设置为指向该存储的源。

## Docker {#docker}

备份工具附带一个 Dockerfile（`tools/Authagonal.Backup/Dockerfile`），用于在 CI 中运行，或在不安装 .NET SDK 的情况下运行：

```bash
docker build -f tools/Authagonal.Backup/Dockerfile -t authagonal-backup .

docker run --rm -v $(pwd)/backups:/backups \
  -e STORAGE_CONNECTION_STRING="..." \
  authagonal-backup --output /backups
```

恢复工具没有镜像；请使用 .NET SDK 运行它（`dotnet run --project tools/Authagonal.Restore`）。

## 定时备份 {#scheduling-backups}

在生产环境中，请按计划运行备份工具（例如每天一次全量备份 + 每小时一次增量备份）：

```bash
# Daily full backup (compressed)
0 2 * * * authagonal-backup --connection-string "$CONN" --output /backups --gzip

# Hourly incremental (compressed), at half past so that it never starts with the full
30 * * * * authagonal-backup --connection-string "$CONN" --output /backups --incremental --gzip
```

嵌入该库的宿主通常会开启变更日志路径、每小时运行增量备份，每天进行一次全量扫描兜底，并定期汇总以限制增量链的长度。

有关这些备份背后的设计，请参阅 [备份 Azure Table Storage：一种实用方法](whitepaper-table-storage-backup)。
