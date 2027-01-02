---
layout: default
title: 迁移
locale: zh-Hans
---

# 从 Duende IdentityServer 迁移

`Authagonal.Migration` 包执行一次性迁移，将 Duende IdentityServer + SQL Server 中的数据迁移到 Authagonal 的存储中。同一个迁移引擎有两种使用方式：

- **托管运行器**（推荐）：运行在你的 Authagonal 宿主内部的后台服务，在部署时执行一次迁移，以获得集群领导权为前提，并且不会阻塞启动。
- **CLI**：`tools/Authagonal.Migration.Cli`，用于针对 Table Storage 目标进行本地/离线运行。

SqlClient 只存在于这个包中，因此不做迁移的宿主永远不会引入它。

## 升级之前：完成未完成的迁移 {#before-you-upgrade-finish-an-unfinished-migration}

**如果早期版本或构建的某次迁移运行中途停止，或在 MFA 阶段结束前失败，请在升级后的服务器接受登录之前，用本版本的 [CLI](#cli) 完成迁移。**

- **原因。** 该次运行写入的用户可能已启用 MFA 但还没有任何因素。在某次 MFA 阶段成功之前，升级后的服务器会在此类用户输入密码后让其重新设置。一旦设置完成，源中的身份验证器将永远不会被导入。
- **托管运行器做不到这一点。** 它在已经开始监听的服务器后台运行（默认 30 秒后启动）。运行 CLI 期间请保持其关闭。
- **您是否受影响？** 如果最后一次正式运行的报告中有 `Mfa:` 错误，或该次运行从未结束，则受影响。要检查，请用本版本的 CLI 加 `--DryRun true` 运行：`MfaCredentialsCreated` 大于 `0` 表示仍有因素需要复制（尚不在目标中的用户的因素也计算在内）。它还会在警告中列出已用自己的因素取代源因素的人。

反复运行 CLI，直到其以 `0` 退出。如果 CLI 无法写入您的目标（因为目标加密 PII 或不是 Azure Table Storage），请在托管运行器无错误完成之前，不要让登录请求到达升级后的服务器。请给运行器一个新的 `Migration:Version`：v0.22.0 之前的版本可能在某个阶段失败的情况下仍把运行标记为已完成，而运行器会跳过已完成的版本。无论目标是什么，它都把该标记保存在 Azure Table Storage 中，因此需要 `Storage:ConnectionString` 或 `Storage:TableServiceUri`。对于像[安装](installation)中所示那样在 `AddAuthagonal` 之前注册其提供程序的 SQL 或 DynamoDB 宿主，在服务器配置中设置这两项中的任何一项，还会把它的 Data Protection 密钥环移到 Azure Blob Storage，已登录的用户因此会被注销；如果您的服务器目前运行时没有这两项设置，请只把它交给 `AddAuthagonalDuendeMigration`，放在它自己的、同时包含 `Migration` 配置节的 `IConfiguration` 中，这样密钥环就留在原处。

## 托管运行器 {#hosted-runner}

在 `AddAuthagonal` 之后添加它（它依赖于存储、密钥提供程序和集群领导权）：

```csharp
builder.Services.AddAuthagonal(builder.Configuration, c => c.UseAzureStorage(blob, table));
builder.Services.AddAuthagonalDuendeMigration(builder.Configuration);

var app = builder.Build();
app.MapAuthagonalEndpoints();
app.MapAuthagonalDuendeMigration();   // GET /admin/migration/status
```

第二个 `Map` 调用是必需的，并且需要单独调用：这个包引用了 `Authagonal.Server`，因此 `MapAuthagonalEndpoints` 无法触及它。缺少这一调用时，`GET /admin/migration/status` 会返回 404，与 `IdentityAdmin` 策略拒绝你的访问时无法区分，此时运行器会在启动时记录一条警告说明这一点。

通过 `Migration` 配置节进行配置：

```json
{
  "Migration": {
    "Enabled": true,
    "DryRun": false,
    "Version": "1",
    "UsersMode": "CreateOnly",
    "MigrateClients": true,
    "MigrateRefreshTokens": false,
    "LeaseWaitMinutes": 10,
    "StartupDelaySeconds": 30,
    "Source": { "ConnectionString": "Server=...;Database=Identity;..." }
  }
}
```

运行器会：

1. 等待 `StartupDelaySeconds`（让预置数据的服务先完成；启动永远不会被阻塞）。
2. 如果 `Version` 已经存在一个 `Completed` 且非 `DryRun` 的标记，则跳过。
3. 最多等待 `LeaseWaitMinutes` 以成为集群领导者（只有一个 Pod 运行迁移）。
4. 写入 `Started` 标记，运行迁移引擎，然后写入带有报告的 `Completed`/`Failed` 标记。

运行中途失去领导权会取消迁移引擎；新的领导者会重新运行，这是安全的，因为每一轮处理都是幂等的。可在 `GET /admin/migration/status`（受 `IdentityAdmin` 策略保护）查看进度。

## CLI {#cli}

```bash
docker run authagonal-migration \
  --Source:ConnectionString "Server=sql.example.com;Database=Identity;User Id=...;Password=...;" \
  --Target:ConnectionString "DefaultEndpointsProtocol=https;AccountName=...;AccountKey=...;TableEndpoint=https://..." \
  --DryRun true --UsersMode CreateOnly
```

（镜像名称之后不加 `--` 分隔符。）或者从源码运行：

```bash
dotnet run --project tools/Authagonal.Migration.Cli -- \
  --Source:ConnectionString "Server=...;Database=...;" \
  --Target:ConnectionString "DefaultEndpointsProtocol=https;..." \
  --DryRun true
```

在连接或写入任何东西之前会先检查命令行。遇到工具不认识的参数、缺少值的选项或无法读取的值（开关被赋予 `true` 或 `false` 以外的值、不存在的模式）时，会报告该问题，工具以 `1` 退出。单独出现的开关表示 `true`；`--dry-run` 与 `--DryRun` 相同；名称和值忽略大小写。`--help` 列出各个选项。试运行不向目标写入任何内容，也不在其中创建表。

## 迁移哪些内容 {#what-gets-migrated}

| 来源（SQL Server） | 目标 | 说明 |
|---|---|---|
| `AspNetUsers` + `AspNetUserClaims` | 用户 + 邮箱/姓名索引 | ID 原样保留。声明折叠：`given_name`→FirstName，`family_name`→LastName，`company`→CompanyName，`org_id`→OrganizationId（xmlsoap 变体同样适用）；邮箱声明被丢弃；其余一切 → 自定义属性。声明类型的比较不区分大小写，因此 `Company`、`company` 和 `COMPANY` 是同一个声明，其他任何声明类型（例如 `Industry`）无论大小写，都会作为同一个自定义属性迁移过来；声明按声明的 `Id` 顺序读取，同一类型有多行时以最后一行为准。空的密码哈希（仅使用外部 SSO 的用户）没有问题。如果源 `AspNetUsers` 中存在这些列，`FirstName`、`LastName`、`DateCreated`、`IsBlocked`、`IsDeleted`、`ChangePassword` 和 `PhoneNumberConfirmed` 列也会一并迁移（适用于 IdentityExpress 风格的架构；没有这些列的普通 Duende 架构仍照常迁移）：非空的 `FirstName`/`LastName` 列优先于 `given_name`/`family_name` 声明；被封禁或已删除的用户会以停用状态迁移（`IsActive = false`，因此无法登录）；`DateCreated` 成为用户的创建日期（否则为迁移时间）；`ChangePassword` 会让用户在首次使用密码登录时必须修改密码；`PhoneNumberConfirmed` 与电话号码一并保存（见下文）。BCrypt、ASP.NET Identity V2 和 ASP.NET Identity V3（Microsoft 的所有 PRF：HMAC-SHA1、SHA256、SHA512）哈希可直接验证，并在下次登录时升级为原生 PBKDF2。 |
| `AspNetUserLogins` | UserLogins | 目标中已挂在另一个用户上的登录保留在那里，并给出警告；当源中同一提供方和键有多行时，优先未删除的，其次未封禁的，再次取最小的用户 ID |
| `AspNetRoles` + `AspNetUserRoles` | 角色 + 用户角色关联 | 角色 ID→名称映射用于解析用户的角色分配 |
| `ApiScopes` + `IdentityResources` | 作用域 | 跳过已存在（预置）的名称；复制作用域声明 |
| Duende `Clients` + 子表 | 客户端 | 密钥按摘要长度标记为 `SHA256$`/`SHA512$`（其他的会被丢弃并给出警告）；跳过已过期的密钥；配置中预置的客户端优先（迁移时跳过） |
| Duende `ApiResources` | （扁平化） | 受众 → 由迁移创建的客户端；资源声明 → 由迁移创建的作用域 |
| `SamlProviderConfigurations` | SamlProviders + SsoDomains | `AllowedDomains` CSV 被拆分为 SSO 域名记录 |
| `OidcProviderConfigurations` | OidcProviders + SsoDomains | 同样拆分域名 |
| `AspNetUserTokens`（`AuthenticatorKey`、`RecoveryCodes`） | MfaCredentials | TOTP 密钥从 base32 转为受保护形式（`duende-totp`）；恢复码经过哈希（`duende-rc-{n}`）；仅适用于启用了 `TwoFactorEnabled` 的用户；对于本次运行创建的用户，在其行之前写入；目标中已有任何已确认凭据的用户会被跳过 |
| Duende `PersistedGrants`（刷新令牌） | 授权 | **针对标准 Duende 无法实现**，见下文。需要同时设置 `MigrateRefreshTokens` *和* `SourceGrantKeysAreUnhashed`；否则会跳过并给出警告，用户需要重新登录。 |

### 密码修改、手机号确认、声明与列类型 {#password-change-phone-confirmation-claims-and-column-types}

源中存在下列 `AspNetUsers` 可选列和声明时才会读取；没有这些列和声明的源仍照常迁移。

- **`ChangePassword` 会变成强制修改密码。** `ChangePassword` 列已设置的用户（`bit` 类型，或非零即表示已设置的整数类型；列不存在或为 NULL 视为未设置）迁移后会带上 `PasswordChangeRequired` 标记。该标记并不会让密码失效，而是阻止会话的建立：用户首次使用密码登录时，在通过密码以及该用户已有或必须注册的所有 MFA 步骤之后，不会签发会话，登录会返回 `403`，其中包含 `password_change_required` 和一个一次性的 `resetToken`，这与忘记密码邮件中所带的令牌是同一类。登录应用会将该响应引导到它的重置页面（`/reset-password?p=<token>&reason=password_change_required`），页面会说明用户为何来到这里；在那里设置新密码即可清除该标记，之后的登录就是普通登录。只有密码登录会受到限制：SAML、OIDC 和通行密钥登录不受影响。参见[认证 API](auth-api#login)。
- **`PhoneNumberConfirmed` 也会迁移过来**（读取方式与 `ChangePassword` 相同），管理 API 会将它与 `phone` 一起返回：在获取、列表、搜索、按邮箱查询和更新的响应中为 `phoneNumberConfirmed`（参见[管理 API](admin-api#users)）。令牌和 userinfo 不变：不会输出 `phone_number_verified`。
- **所有声明类型都不区分大小写，`Company` 和 `Industry` 只是其中的例子。** `Company`、`company` 和 `COMPANY` 都会设置用户的公司名称；其他任何声明类型无论大小写都是同一个自定义属性：`Industry`、`industry` 和 `INDUSTRY` 会作为一个属性迁移过来（以最后读取的那一行声明的拼写为准）。
- **无法读取的标志列会导致用户这一轮失败。** 如果 `ChangePassword`、`PhoneNumberConfirmed`、`IsBlocked` 或 `IsDeleted` 列既不是 `bit` 也不是整数类型，用户这一轮会失败且不会写入任何用户，而不是把这些用户当作标志未设置来迁移。
- **源列类型。** 类型为 `datetimeoffset`、`datetime` 或 `datetime2` 的 `DateCreated` 都可以读取（`datetime` 和 `datetime2` 不带偏移量，按 UTC 读取），以区分大小写的排序规则（例如 `Latin1_General_100_CS_AS`）创建的源数据库也能完整迁移，不会丢失任何内容。测试套件对每种情况各迁移一例。

### 一个邮箱地址，一个用户 {#one-email-address-one-user}

Authagonal 每个邮箱地址（不区分大小写）只保存一个用户，而 Duende 源中可能有多个。用户阶段把地址分给其中一个，跳过其余的，并发出列出双方 ID 的警告：

1. 目标中已有的用户保留该地址，除非 `Upsert` 把他改到另一个地址；
2. 在 `CreateOnly` 下，目标中已有的行不会被重写，因此它无法获得在那里并未持有的地址；
3. 否则，未删除的源行胜过已删除的，其次未封禁的胜过已封禁的，再次按序数顺序取最小的 ID。

被目标拒绝的行会在其他行之后重试，只要这样还能再写入一行，因此在 `Upsert` 下，一个用户放弃的地址会归到现在拥有它的用户，无论谁先写入。两个互换了地址的用户会互相阻塞，两者都会被报告并保持原样。

对于目标中没有行的被跳过用户，任何以其 ID 为键的内容（外部登录、MFA、刷新令牌）都不会写入，各阶段把略过的部分计为跳过。已有行的被跳过用户保持原样：源中关于该行的其他内容（包括停用）都不会应用，但其登录、因素和刷新令牌仍会复制。警告会说明这一点。跳过的行是警告而非错误：运行会完成，CLI 以 `0` 退出，因此请阅读报告中的警告。要把地址分给另一行，请在源中更正邮箱（如果持有者已在目标中，还要将其删除），然后重新运行。

### 双因素用户 {#two-factor-users}

无论能否复制因子，`TwoFactorEnabled` 都会作为 `MfaEnabled` 带过来。只迁移身份验证器密钥和恢复码，且仅限开启了双因素的用户：ASP.NET Identity 在用户首次访问其设置页面时就创建密钥，因此双因素关闭时该密钥可能从未验证过，密钥和恢复码都不会复制。在 ASP.NET Identity 中，没有身份验证器密钥的双因素通常意味着邮件或短信验证码，这些没有可复制的内容。为这些用户关闭 MFA 会去掉他们原有的保护，因此保持开启：在下次登录时（通过密码，或通过要求 MFA 质询的 SAML 或 OIDC 连接），无论客户端的 `MfaPolicy` 如何，都会在获得会话之前被要求设置一个因子。在此之前，仅凭他们的第一因素就决定了谁来注册。

本次运行创建的用户会先获得其身份验证器密钥和恢复码，然后才写入其行，因此本次运行可以写入一个已经在提供登录服务的目标。当 `Upsert` 为目标中已有的用户开启 MFA 时，顺序相同。如果某个因子无法存储，则不写入该行，用户阶段失败，重新运行即可完成。在末尾的 MFA 阶段处理到他们之前，在运行读取用户期间于源中开启双因素的用户仍可能开启了 MFA 却没有因子，[早期运行遗留成这样](#before-you-upgrade-finish-an-unfinished-migration)的用户也一样。

以 `Upsert` 重新运行时，对于在目标中开启了 MFA 且拥有已确认因子的用户，无论源数据如何都不会关闭其 MFA。因此，在该用户迁移后于源中关闭双因素不会影响到他；如有需要，请在目标中重置。

**已知限制：由早期版本或构建迁移的账户。** 其运行会复制双因素关闭用户的密钥和恢复码，其 `Upsert` 重跑可能在目标中已登记因子的情况下关闭 MFA。运行本版本不会改变这两种情况。需要排查的是源中 `TwoFactorEnabled` 为 false 的用户；`GET /api/v1/profile/{userId}/mfa` 可显示哪些需要处理：

- `enabled` 为 `false`，而 `methods` 中列出了名称不以 `(pending)` 结尾的因子：MFA 关闭但仍存有因子，仅凭密码即可添加登录方式。
- `methods` 中列出了 id `duende-totp` 或 `duende-rc-{n}`：账户上仍有源的密钥或恢复码，MFA 开启后会被接受为第二因素。

`DELETE /api/v1/profile/{userId}/mfa` 删除所有因子、关闭 MFA 并结束该用户的会话；在 `Required` 策略下，用户在下次登录时重新登记。`DELETE /api/v1/profile/{userId}/mfa/{credentialId}` 只删除一个。

运行会发出警告，给出带过来时开启了 MFA 却没有因子的用户数量（从未完成的因子设置不算作因子），以及其中前 20 个 ID（按 ID 顺序），以便您事先告知他们或重置他们。

## 选项 {#options}

| 选项 | 默认值 | 说明 |
|---|---|---|
| `Enabled` | `false` | 托管运行器的总开关 |
| `DryRun` | `false` | 遍历来源并生成完整的验证报告（ID 字符集/长度、重复邮箱、表/列清单、每轮处理的计数），但不写入任何内容。它的用户和登录计数以及冲突警告，与针对当前状态目标的正式运行一致，只有一个例外：试运行不修复任何索引，因此当目标中某个未按邮箱建立索引的用户与他人共用一个地址时，它可能把另一个用户指为胜出者 |
| `Version` | `"1"` | 运行标记。递增它即可重新运行一次增量同步。只有 `Completed` 且非 `DryRun` 的标记会阻止重新运行 |
| `UsersMode` | `CreateOnly` | `CreateOnly` 跳过已存在的用户；`Upsert` 会覆盖。**切换后切勿使用 `Upsert`**：它会用源数据覆盖此后在这里发生的变更（密码、锁定、停用、安全戳、资料字段）。在这里拥有已确认因子的用户，MFA 保持开启。[会覆盖哪些内容](#what-an-upsert-rerun-overwrites)。 |
| `MigrateClients` | `true` | 迁移 OAuth 客户端。配置中预置的客户端始终优先，已存在的客户端会被跳过 |
| `MigrateRefreshTokens` | `false` | 包含有效的刷新令牌。需要 `SourceGrantKeysAreUnhashed` |
| `SourceGrantKeysAreUnhashed` | `false` | 声明来源的 `PersistedGrants.Key` 原样保存了句柄。只有使用自定义授权存储的 fork 版本才成立 |
| `Source:ConnectionString` | *（无）* | 来源 Duende SQL Server 的连接字符串 |
| `MaxDegreeOfParallelism` | `32` | 高数据量处理轮次（用户、外部登录、MFA、刷新令牌）的写入并发上限。对于规模较小或容易被限流的账户请调低；`1` 为完全顺序执行 |
| `LeaseWaitMinutes` | `10` | 托管运行器：等待集群领导权超过此时长后放弃；之后的重启会再次尝试 |
| `StartupDelaySeconds` | `30` | 托管运行器：开始前的延迟，以便预置数据的服务先完成，并且不阻塞启动 |

## 幂等性与增量同步 {#idempotency--delta-sweeps}

每一轮处理都是幂等的（已存在则跳过，MFA ID 具有确定性），因此可以安全地重新运行迁移。如果运行在写入用户行与其邮箱索引之间停止，那么直到下一次运行为该用户建立索引之前，都无法按邮箱找到他。可以在切换前几天先运行一次，然后在临近切换时递增 `Version`，执行最后一次增量同步，以纳入此后注册的用户。已存在的记录会被跳过（在 `Upsert` 模式下则会被更新），永远不会重复。

一次只运行一个迁移：不要在托管运行器旁边同时运行 CLI，也不要同时运行两个 CLI。如果某次运行发现另一个运行刚刚写入了某个用户的行，它会撤回自己为该用户写入的因子，而这些因子同时也是另一个运行的。它的 MFA 阶段会再次复制它们，但如果它的用户阶段失败，该用户就会处于开启了 MFA 却没有因子的状态。

### `Upsert` 重新运行会覆盖哪些内容 {#what-an-upsert-rerun-overwrites}

对于目标中已有的用户，`Upsert` 重新运行会用根据源构建的记录替换该用户记录。不做任何合并，因此此后在这里所做的更改都会丢失：

- **密码**：采用源中的哈希。在这里设置或重置的密码消失；源中没有密码的用户之后也没有密码。仍在等待地址确认的密码或声明更改会被丢弃。
- **安全戳**：采用源中的值；源中没有时生成新值。
- **锁定与失败次数**：锁定结束时间、是否适用锁定以及登录失败次数都取自源，因此在这里设置的锁定会被解除。
- **停用被撤销**：除非源中为该用户设置了 `IsBlocked` 或 `IsDeleted`，否则用户处于启用状态。
- **SCIM 删除被撤销**：删除标记被清除，外部 ID 以及由哪个 SCIM 客户端创建该用户的记录也被清除，因此该客户端在租户级 SCIM 端点上不再能看到该用户。
- **邮箱及其确认状态**：采用源中的地址和 `EmailConfirmed`。正在等待目录[已变更的地址](scim#a-change-of-address)得到证明的账户继续等待，除非源中是它最后一次得到证明的地址。
- **个人资料字段**：名、姓、公司、组织 ID 和自定义属性取自源的列和声明，因此在这里添加的自定义属性会被移除。电话号码及其确认状态、强制修改密码标记也取自源。区域设置和上次登录时间被清空，创建日期为源的 `DateCreated`，没有则为运行时间。
- **角色**：取自源的 `AspNetUserRoles`。在这里授予的角色被移除，在这里撤销的角色会恢复。
- **MFA 重置会被撤销**：对于在源中开启了双重验证、且重置后未在这里注册任何因素的用户，源中的身份验证器密钥和恢复代码会再次写入，并开启 MFA。在这里已经用过的恢复代码可以再次使用。

在这里有已确认因素的用户保持 MFA 开启，在这里添加的外部登录保留，运行不会写入组织成员关系。

在这样的重置之后用 `CreateOnly` 重新运行，同样会把这些因素写回，但 MFA 保持关闭，此后设置身份验证器应用会得到 `409` 应答。再次重置该用户即可删除它们。

在这里删除的用户已不在目标中，因此无论哪种模式，重新运行都会再次创建他们。

**上线后不要再次运行迁移。** 如果必须运行，请先在源中停用那些在这里已被停用或删除的用户：如果源有 `IsBlocked` 或 `IsDeleted` 列则设置它们，或将这些用户从源中移除，这样他们在这里的记录保持原样。

## 不会迁移的内容 {#what-is-not-migrated}

- **针对标准 Duende 的有效刷新令牌。** Duende 的 `DefaultGrantStore` 从不持久化刷新令牌的句柄：`PersistedGrants.Key` 保存的是 `base64(SHA-256(handle + ":" + grantType))`，查找时会对提交的句柄再次进行哈希。因此无法从来源数据库中恢复句柄，迁移过来的记录将永远无法兑换，这比不迁移更糟糕，因为报告会把它们计为已创建，而问题直到切换后的第一次令牌刷新时才会暴露出来。请按照用户需要重新登录一次来规划切换，或者在过渡期间运行一个双读兼容层。`SourceGrantKeysAreUnhashed` 只为授权存储原样持久化句柄的 fork 版本而存在，并且这样的 fork 版本还需要自行负责把 `PersistedGrants.Data` 从 Duende 的 `RefreshToken` 结构转换为 `RefreshTokenData`。
- **SCIM 令牌和组**、**用户预配记录**：Duende 中没有对应项；从空开始。如果你的应用已经持有迁移过来的用户，它必须在这些用户的 `/try` 答复中返回 `alreadyExists: true`，否则首次预配失败时会删除他们的应用账户（参见[用户已有的应用](provisioning#apps-the-user-already-had)）。
- **签名密钥**：没有自动化。若要让现有令牌在切换后继续有效，请从 Duende 导出 RSA 签名密钥，并在临近切换时将其导入 `SigningKeys` 表。

## 切换策略 {#cutover-strategy}

要升级一个早期迁移运行未完成的部署？请先阅读[升级之前](#before-you-upgrade-finish-an-unfinished-migration)。

1. 以不启用的状态部署（`Enabled=false`）。
2. `Enabled=true, DryRun=true` → 重启 → 在 `/admin/migration/status` 查看报告。
3. `DryRun=false` → 重启 → 确认标记为 `Completed`，并抽查登录情况。
4. 递增 `Version` 执行最后一次增量同步，然后将客户端/BFF 重新指向 Authagonal。**预计会有一次强制重新登录**，见上文。
5. 持续监控；回滚 = 重新指向未受改动的 Duende 部署。

## NDJSON 用户导入 {#ndjson-user-import}

同一个 `Authagonal.Migration` 包中还有第二个独立的导入来源：使用扁平的 NDJSON 文件（每行一个 JSON 对象）而不是实时数据库连接，并且只导入用户，不导入客户端、角色、作用域或联合配置。它专为迁移旧应用自有的用户表而设计（手工实现的 ASP.NET Identity 存储、导出为 bcrypt 的 Rails/Devise 表、使用 scrypt 的 Node 应用等），让用户可以继续使用原来的密码登录，同时在其下次成功登录时透明地重新哈希为原生 PBKDF2，这与上文 Duende 导入器所依赖的延迟重新哈希路径相同。

### 记录结构 {#record-schema}

每行一个 JSON 对象。`email` 是唯一的必填字段；其他所有字段都是可选的。**未知的顶层字段会导致该行失败**（默认严格模式），除非传入 `--AllowUnknownFields true`。

| 字段 | 类型 | 说明 |
|---|---|---|
| `email` | string | 必填。必须是看起来合理的邮箱地址。作为不区分大小写的去重键。 |
| `username` | string | `AuthUser` 中没有专门的列，存储在 `CustomAttributes["username"]` 中。 |
| `givenName` | string | → `AuthUser.FirstName` |
| `familyName` | string | → `AuthUser.LastName` |
| `displayName` | string | 没有专门的列，存储在 `CustomAttributes["displayName"]` 中。 |
| `emailVerified` | bool | → `AuthUser.EmailConfirmed`。缺省时默认为 `false`。 |
| `passwordHash` | string | → `AuthUser.PasswordHash`，**原样**存储。`PasswordHasher` 在登录时能识别的任何格式（bcrypt `$2a$`/`$2b$`/`$2x$`/`$2y$`、ASP.NET Identity V3、scrypt `$s2$`）都可直接验证，并从那时起升级为原生 PBKDF2。除了非空之外不做任何检查，格式错误的哈希只会在登录时验证失败，这与不经迁移时的情况相同。对于仅使用 SSO / 无密码的用户请省略。 |
| `roles` | string[] | → `AuthUser.Roles` |
| `organizationId` | string | → `AuthUser.OrganizationId` |
| `attributes` | object (string→string) | 合并到 `AuthUser.CustomAttributes` 中 |
| `phoneNumber` | string | → `AuthUser.Phone` |
| `disabled` | bool | → `AuthUser.IsActive = !disabled`。缺省时默认为启用状态。停用现有账户还会使邮件发给它的链接失效，见下文。 |
| `createdAt` | string (ISO 8601) | → `AuthUser.CreatedAt`。缺省时默认为导入时间。 |
| `externalId` | string | → `AuthUser.ExternalId`，Duende 导入器用来存放来源数据库用户 ID 的同一个字段。 |

当 `--OnDuplicate update` 停用一个启用中的账户时（`"disabled": true`），邮件发给它的密码重置、邀请和邮箱验证链接
会失效，即使账户再次启用也保持失效：导入会给账户一个新的安全戳，并移除其重置和邀请授权。
再次导入同一条记录两者都不会改变。结束的只有链接；与管理员停用不同，导入不会撤销账户的其他授权，例如刷新令牌。

示例文件（5 行）：

```ndjson
{"email":"ada.lovelace@legacy.example.com","givenName":"Ada","familyName":"Lovelace","passwordHash":"$2b$12$KIXQ8N6Qe0m6b6b6b6b6bOQe0m6b6b6b6b6b6b6b6b6b6b6b6b6b6","roles":["admin"],"organizationId":"org-legacy-1","externalId":"42"}
{"email":"bob@legacy.example.com","emailVerified":true,"attributes":{"dept":"eng"},"createdAt":"2019-03-04T00:00:00Z"}
{"email":"carol@legacy.example.com","disabled":true,"phoneNumber":"+61400000000"}
{"email":"dave@legacy.example.com","username":"dave1998","displayName":"Dave K."}
{"email":"erin@legacy.example.com"}
```

### CLI {#cli-1}

```bash
dotnet run --project tools/Authagonal.Migration.Cli -- import-ndjson-users \
    --Input ./users.ndjson \
    --Target:ConnectionString "DefaultEndpointsProtocol=https;AccountName=...;AccountKey=...;TableEndpoint=https://..." \
    --DryRun true \
    --OnDuplicate skip \
    --BatchSize 500 \
    --AllowUnknownFields false \
    --ContinueOnError false \
    --AllowPlaintextPii true
```

目标（Azure Table Storage）和 PII 明文关卡与上文的 Duende CLI 相同，该来源会直接把 `AuthUser` 行写入 Table Storage，而不经过宿主注册的 `IFieldCipher`/`IIndexTokenizer`，因此除非 `--AllowPlaintextPii true` 确认目标两者均未配置，否则它会拒绝运行（或者你也可以改为把 `NdjsonUserImportEngine` 接入宿主自己的 DI 容器，在那里这些扩展点能够正常解析）。与 Duende CLI 不同，这里没有 `--AllowPlaintextSecrets` 关卡：该来源从不写入 MFA TOTP 种子或 OAuth 客户端密钥，只写入用户资料字段和原样存储的密码哈希。

### 选项 {#options-1}

| 选项 | 默认值 | 说明 |
|---|---|---|
| `--Input` | *（必填）* | NDJSON 文件的路径 |
| `--Target:ConnectionString` | *（必填）* | Azure Table Storage 连接字符串 |
| `--DryRun` | `false` | 解析并校验每一行，针对目标解析重复项，生成完整报告，不写入任何内容 |
| `--OnDuplicate` | `skip` | 当某行的邮箱（不区分大小写）已与现有用户匹配时如何处理：`skip`（保持不变，幂等）、`update`（将该行中出现的字段合并到现有用户上）或 `fail`（直接中止整个运行） |
| `--BatchSize` | `500` | 每隔多少行输出一条进度日志。这不是批量写入机制，`IUserStore` 没有批量 API，因此每次导入/更新仍然是一次存储调用 |
| `--AllowUnknownFields` | `false` | 接受并忽略上述结构之外的顶层 JSON 属性，而不是让该行失败 |
| `--ContinueOnError` | `false` | 即使有一行或多行解析/校验失败，也以 0 退出。不适用于 `--OnDuplicate fail`，后者无论是否设置此标志都会中止运行 |

### 汇总输出与退出码 {#summary-output--exit-codes}

报告以 JSON 格式输出：`TotalLines`、`Imported`、`Updated`、`Skipped`、`Failed`，以及前 20 条 `Failures`（`LineNumber` + `Reason`）。空行不计入任何项。退出码：

- `0`：成功（或者在 `--ContinueOnError true` 下有一行或多行失败）
- `1`：有一行或多行解析/校验失败，且未设置 `--ContinueOnError`
- `2`：运行被中止：`--OnDuplicate fail` 遇到了已存在的邮箱

缺少必需的选项或出现工具无法理解的参数时，同样以 `1` 退出，且不会连接任何东西。

### 幂等性 {#idempotency}

在默认的 `--OnDuplicate skip` 下，使用未改动的文件重新运行时，第二次将不产生任何效果：邮箱已存在的每一行都计为跳过，不写入任何内容。`update` 也可以安全地重新运行（它总是重新应用相同的字段）；`fail` 适用于永远不应悄悄与现有账户冲突的一次性导入。

### 不会导入的内容 {#what-is-not-imported}

- **角色、作用域、OAuth 客户端、联合配置。** 该来源只包含用户：如果你还需要这些，请参见上文的 Duende 导入器。
- **MFA 凭据、外部登录。** 不属于该结构；请在导入后通过标准的 MFA 设置 / SSO 流程添加。
