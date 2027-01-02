---
layout: default
title: 预配
locale: zh-Hans
---

# TCC 预配

Authagonal 使用 **Try-Confirm-Cancel（TCC）** 模式将用户预配到下游应用中。这确保在用户获得访问权限之前所有应用都已同意，并且任何应用拒绝时都能干净地回滚。

## 预配何时运行 {#when-provisioning-runs}

无论用户通过哪条路径创建，只要创建了用户，预配就会自动运行；唯一的例外是受邀用户，他们不在邀请时预配，而是在首次通过带有 `ProvisioningApps` 的客户端授权时预配：

| 端点 | 触发条件 |
|---|---|
| `POST /api/v1/profile/` | 管理员创建用户 |
| `POST /api/auth/register` | 自助注册 |
| SAML ACS（`POST /saml/{id}/acs`） | 首次 SSO 登录（新用户） |
| OIDC 回调（`GET /oidc/callback`） | 首次 SSO 登录（新用户） |
| SCIM（`POST /scim/v2/Users`） | 身份提供方预配 |
| `GET /connect/authorize` | 首次通过配置了 `ProvisioningApps` 的客户端进行授权 |

已经预配过的应用/用户组合会被跳过（记录在 `UserProvisions` 表中）。通过 SCIM 进行的[组织准入](#organization-admission)会再次询问每个应用；而带有 `active: false` 的组织范围 `POST` 会直接创建账户，不询问任何应用。

用户创建路径会预配到**所有已配置的应用**中。授权端点只预配到该客户端的 `ProvisioningApps` 列表中的应用。

**被拒绝时：**如果任何预配应用在 Try 阶段拒绝了该用户、某个回调失败，或者在各个确认之后事务失败，那么每个可能为该用户保留了内容的应用都会被取消或补偿（参见[失败与补偿](#failure-and-compensation)），新创建的用户则由创建用户的各条路径共用的同一套回滚来撤销（参见[已创建用户的回滚](#rollback-of-a-created-user)）。用户要么同时存在于 Authagonal 和所有已预配的应用中，要么哪里都不存在。这避免了创建一半的用户。调用方看到的结果取决于路径：

| 路径 | 响应 |
|---|---|
| 管理员创建（`POST /api/v1/profile/`）、自助注册 | `422 Unprocessable Entity`，附带拒绝原因 |
| SAML ACS、OIDC 回调 | `400 Bad Request`，`{ "error": "provisioning_rejected", "message": "..." }` |
| SCIM 创建，客户端范围 | SCIM `400`，`scimType: invalidValue`，附带固定的消息（下游应用的文本不会回传给身份提供方） |
| SCIM，组织范围 | 参见[组织准入](#organization-admission) |
| 无密码账户认领确认 | JSON 形式的 `400 provisioning_rejected`；若是浏览器点击，则重定向到 `/login?error=provisioning_rejected&error_description=...`（参见[升级用户](user-upgrade)） |
| `GET /connect/authorize` | 带着 `error=access_denied` 重定向回客户端 |

管理员创建请求接受 `skipProvisioning: true`，适用于本身就是预配目标的第一方调用方：它正在设置该用户，不希望自己的回调在中途被再次调用。此时不会为该用户预配任何内容，也不会调用任何应用。

## 配置 {#configuration}

### 1. 定义预配应用
{: id="1-define-provisioning-apps"}

在 `appsettings.json` 中：

```json
{
  "ProvisioningApps": {
    "my-backend": {
      "CallbackUrl": "https://api.example.com/provisioning",
      "ApiKey": "secret-bearer-token",
      "TryTimeoutSeconds": 60
    }
  }
}
```

`TryTimeoutSeconds` 是可选的（默认 60）。该值完整适用于通过 SCIM 将某人加入组织或重新启用其成员资格时的 Try，以及 `/groups/try`；其他所有 Try（注册、登录、管理员创建）无论该值是多少，最多等待 10 秒就会放弃。如果下游应用在这两种调用期间要执行实际工作，请调高该值。Confirm、Cancel 和 Deprovision 始终使用较短的固定超时（10 秒），不可调整；这些操作应当始终是轻量的。如果在配置中将该值设为 0 或更小，宿主将拒绝启动，并指出该设置项。

只有在未注册 `IProvisioningAppStore` 时才会读取 `ProvisioningApps` 配置节。Azure Table、AWS 和 SQL 提供程序各自都会注册一个，此时库会改为从存储中解析应用（参见[自定义应用解析](#custom-app-resolution)），因此使用持久化提供程序时，请通过管理 API 而不是在 `appsettings.json` 中定义应用。

`ReceiveGroups` 是可选的（默认 `false`）：启用后该应用还会收到[组回调](#group-callbacks)。

### 2. 将应用分配给客户端
{: id="2-assign-apps-to-clients"}

每个客户端通过客户端记录上的 `provisioningApps` 字段声明其用户必须被预配到哪些应用中。请通过客户端管理 API 设置该字段（`Clients` 预置配置不包含此字段）。创建客户端时会绑定整条记录，而 `PUT /api/v1/clients/{clientId}` 会把你发送的字段合并到已存储的客户端上，因此只携带 `provisioningApps` 的请求不会改动客户端的其余部分：

```
PUT /api/v1/clients/web-app
{
  "provisioningApps": ["my-backend"]
}
```

当用户通过 `web-app` 授权时，如果尚未预配到 `my-backend`，就会被预配进去。

## TCC 协议 {#tcc-protocol}

Authagonal 会向你的预配端点发起三类 HTTP 调用。它们都使用 `POST`、JSON 正文以及 `Authorization: Bearer {ApiKey}`。

### 阶段 1：Try {#phase-1-try}

**请求：**`POST {CallbackUrl}/try`

```json
{
  "transactionId": "a1b2c3d4...",
  "userId": "user-id",
  "email": "user@example.com",
  "firstName": "Jane",
  "lastName": "Doe",
  "organizationId": "org-id-or-null",
  "customAttributes": { "key": "value" }
}
```

值为 null 的字段（包括用户没有自定义属性时的 `customAttributes`）会从载荷中省略。`organizationId` 是账户自身的值；当该用户在此组织中被停用或已被移除时，会省略该字段。

**预期响应：**

| 状态码 | 正文 | 含义 |
|---|---|---|
| `200` | `{ "approved": true }` | 用户可以被预配。应用创建一条**待定**记录。 |
| `200` | `{ "approved": false, "reason": "..." }` | 用户被拒绝。不创建记录。 |
| `2xx` | 空正文 | 视为批准。 |
| `2xx` | 无法解析的正文 | 视为批准，[组织准入](#organization-admission)除外。 |
| 非 2xx | 任意 | 视为失败。 |

请返回明确的 `approved` 值。正文无法按 JSON 读取的响应会被视为批准，因此一个配置错误、以 HTML 页面回应 `200` 的端点会批准所有用户。[组织准入](#organization-admission)是例外：在那里这算作失败。

`transactionId` 标识本次预配尝试。你的应用应将其与待定记录一起保存。

批准的响应还可以返回 `organizationId`、`customAttributes` 和 `emailVerified`。Authagonal 会把它们合并到用户上：`organizationId` 仅在用户尚无组织时生效（同一事务中后面的应用能看到先前的分配）；`customAttributes` 的条目逐键合并；`emailVerified: true` 会将用户的电子邮件标记为已确认（当下游应用已经验证过该地址时使用；随后自助注册会跳过验证邮件）。`organizationId` 和这些属性都会进入令牌（`org_id` 声明；自定义属性则通过作用域的 `UserClaims` 配置）。合并后的值会在所有应用都确认之后保存到用户上。在[组织准入](#organization-admission)中，`organizationId` 会被忽略。

响应还可以返回 `alreadyExists: true`（布尔值，缺省为 `false`），表示应用在本事务之前就已持有该用户，例如通过迁移带入的用户没有预配记录。参见[用户已有的应用](#apps-the-user-already-had)。

### 阶段 2：Confirm {#phase-2-confirm}

只有当**所有**应用在 Try 阶段都返回 `approved: true` 时才会调用。

**请求：**`POST {CallbackUrl}/confirm`

```json
{
  "transactionId": "a1b2c3d4..."
}
```

**预期响应：**`2xx`（正文任意）。你的应用将待定记录提升为已确认。非 2xx 响应或超时（10 秒）都算作确认失败。只读取状态码，因此正文大小没有影响。成功响应表示你的应用现在持有该用户的账户，无论它此前对 `/try` 作何答复：参见[用户已有的应用](#apps-the-user-already-had)。

### 阶段 3：Cancel {#phase-3-cancel}

当事务失败时调用，用于清理它所遗留的内容：

- 如果**任何**应用的 Try 被拒绝、失败（超过 1 MiB 的响应算作失败）或超时，**所有已经尝试过的应用都会收到 Cancel**：Try 成功的应用会收到，Try 失败的应用也会收到，因为在拒绝或失败传回 Authagonal 之前，它可能已经做了一些工作（尤其是超时的 Try，在应用一侧可能已经完成）。
- 如果某个应用的 Confirm 失败，失败的应用和所有尚未确认的应用都会收到 Cancel（参见[部分确认失败时](#on-partial-confirm-failure)）。

由于失败的应用也会被取消，Cancel 可能会到达一个并没有该 `transactionId` 对应记录的应用；同样请以 `2xx` 响应。已经持有该用户的应用可能在确认之后收到取消（参见[用户已有的应用](#apps-the-user-already-had)）。

**请求：**`POST {CallbackUrl}/cancel`

```json
{
  "transactionId": "a1b2c3d4..."
}
```

**预期响应：**`200`（正文任意）。你的应用删除待定记录。

失败的 Cancel 会立即再发送一次；如果再次失败，Authagonal 会记录错误并继续：此后不会再重试 Cancel，因为应用自己对未确认记录的过期清理会兜底。作为安全网，你的应用应当**在一段 TTL 之后对未确认的记录进行垃圾回收**（例如 1 小时）。

## 流程图 {#flow-diagram}

```
Authorize Endpoint
    │
    ├─ User authenticated ✓
    ├─ Client requires apps: [A, B]
    ├─ User already provisioned into: [A]
    ├─ Need to provision: [B]
    │
    ├─ TRY B ──────────► App B: create pending record
    │   └─ approved: true
    │
    ├─ CONFIRM B ──────► App B: promote to confirmed
    │   └─ 200 OK
    │
    ├─ Store provision record (userId, "B")
    ├─ Issue authorization code
    └─ Redirect to client
```

### 失败时 {#on-failure}

```
    ├─ TRY A ──────────► App A: create pending record
    │   └─ approved: true
    │
    ├─ TRY B ──────────► App B: rejects
    │   └─ approved: false, reason: "No license available"
    │
    ├─ CANCEL A ───────► App A: delete pending record
    ├─ CANCEL B ───────► App B: delete whatever its try left
    │
    └─ Redirect with error=access_denied
```

### 部分确认失败时 {#on-partial-confirm-failure}

如果某次确认失败，Authagonal 会回滚整个事务：

1. 失败的应用和所有尚未确认的应用都会收到 `POST {CallbackUrl}/cancel`。
2. 失败的应用，以及随后**在本次事务中**已经确认的所有应用（最近确认的先处理），都会通过 `DELETE {CallbackUrl}/users/{userId}` 进行补偿（与[取消预配](#deprovisioning)的调用相同）。之所以也对失败的应用执行删除，是因为它的确认可能在失败传回 Authagonal 之前就已生效（超时，或响应时连接中断），而对于已经越过确认的应用，Cancel 不起任何作用。用户在更早的事务中被预配到的应用不受影响（参见[用户已有的应用](#apps-the-user-already-had)）。
3. 抛出预配错误，调用路径会回滚新创建的用户（对于授权端点，则以错误作答）。

确认失败的事务不会写入任何预配记录，因此重试时会再次尝试所有应用。

如果确认之后的某一步失败，同样会执行这套补偿：写入预配记录，或保存各应用合并到用户上的值（`organizationId`、`customAttributes`、`emailVerified`）。本次事务中已确认的每个应用都会收到 `DELETE`，本次事务写入的预配记录也会被删除。

## 失败与补偿 {#failure-and-compensation}

| 失败的位置 | Authagonal 的处理 |
|---|---|
| 第一次 Try 之前（无法读取应用列表或用户的预配记录，或某个应用没有配置） | 尚未调用任何应用，因此没有需要取消的内容。抛出预配错误，由调用方回滚。 |
| Try 被拒绝、失败或超时 | 所有已经尝试过的应用（包括失败的应用）都会收到 `/cancel`。 |
| Confirm 失败 | 失败的应用和所有未确认的应用会收到 `/cancel`；失败的应用和在它之前已确认的所有应用会收到 `DELETE`。 |
| 写入预配记录或保存合并结果失败 | 本次事务中已确认的每个应用都会收到 `DELETE`。 |
| 补偿用的 `DELETE` 未完成 | 立即再发送一次；如果仍未完成，则记为**待履行（owed）**（见下文）。 |

预配内部的任何失败（包括第一次 Try 之前的存储读取），都会以预配错误的形式传给调用方，因此调用方的回滚会执行。即使发起请求的调用已被放弃，补偿仍会执行：客户端断开连接不会留下应用账户。

### 补偿用的 DELETE 与待履行的删除 {#compensating-deletes-and-owed-deletes}

补偿用的 `DELETE {CallbackUrl}/users/{userId}` 在应用返回 `2xx` 或 `404`（应用中没有该用户的账户，而这正是删除想要达到的结果）时视为**已完成**。任何其他响应，或没有响应，都视为未完成。

未完成的 `DELETE` 会立即再发送一次。如果再次失败，就会记为**待履行（owed）**：每个用户和应用对应一条记录，保存在专用的表中（Azure Table Storage、DynamoDB 和 SQL 中都是 `OwedCompensations`），该表绝不会被当作预配记录读取，因此待履行的删除永远不会被误认为用户已被预配到该应用。该记录包含事务 ID、删除变为待履行的时间、重试次数以及应用最近一次的响应。

随后，待履行补偿重试器会重复发送 `DELETE`，直到应用返回 `2xx` 或 `404`，然后删除该记录。它：

- 在删除变为待履行一分钟后首次发送，每次失败后等待时间加倍，最长一小时；之后保持一小时的间隔，**永不放弃**，并记录每次尝试以及应用的响应；
- 只在集群领导者上运行（独立节点始终是领导者），在没有更早到期的任务时每五分钟读取一次待履行表；
- 只要宿主至少配置了一个应用，即使某个应用已不再配置，也会继续重试，因为这个删除仍待履行；
- 如果用户之后又被预配到该应用（存在比该待履行记录更新的预配记录），则丢弃这条待履行的删除而不发送，因为发送它会删掉后一个事务创建的账户；
- 由 `AddAuthagonal` 注册。使用 `AddAuthagonalCore` 组合并注册自己存储的宿主，需用 `AddHostedService<OwedCompensationRetrier>()` 注册它；没有注册 `IOwedCompensationStore` 的宿主无法记录任何待履行删除：重试器会立即停止，而两次都失败的补偿性 DELETE 只会以 Error 级别记入日志然后被丢弃，应用中的账户会残留，必须手工删除。这样的宿主应当注册一个 `IOwedCompensationStore`。

没有配置任何预配应用的宿主从不读取 `OwedCompensations` 表，也不会看到这些行为。此前配置过应用时遗留的待履行删除会继续保存，一旦配置了应用就会重新处理。`OwedCompensations` 属于默认[备份](backup-restore#default-tables)的表。

### 用户已有的应用 {#apps-the-user-already-had}

强制重新预配（`ReprovisionAsync`）会重新运行所有应用，即使用户已有对应的预配记录。补偿绝不会向这样的应用发送 `DELETE`，只发送 `/cancel`：失败的重新预配不能夺走用户当前已有的应用账户。因此 `/cancel` 也必须撤销该事务的 `/confirm`。如果在本事务运行期间，另一个事务已在该应用中记录了该用户（同一请求发送了两次），处理方式相同：向应用发送 `/cancel`，记录保留。

除此之外，Authagonal 只能通过预配记录得知某个账户。在没有预配记录的情况下已持有该用户的应用（例如其用户由[迁移工具](migration)带入的应用），可以在答复 `/try` 时返回 `alreadyExists: true` 来说明这一点。在该事务中，此应用按用户已有的应用处理：只向它发送 `/cancel`，绝不发送 `DELETE`，无论是立即发送还是记为待办删除。事务成功时仍照常写入预配记录，失败时照常删除。

这样的应用在 `/confirm` 时仍须保证账户存在。对 `/confirm` 的成功响应表示应用现在持有该用户的账户，无论它此前对 `/try` 作何答复：在两次调用之间，同一人的另一次登录可能失败并导致该账户被删除。发现账户已不存在的应用应重新创建它，或者以错误答复 `/confirm`；错误会使事务失败，从而在下次登录时再次询问。

### 已创建用户的回滚 {#rollback-of-a-created-user}

先创建用户再预配的各条路径，在预配失败时会通过**同一套共用的回滚**来撤销：

| 调用方 | 响应 |
|---|---|
| 自助注册（`POST /api/auth/register`） | `422`，`provisioning_rejected` |
| 管理员创建（`POST /api/v1/profile/`） | `422`，`provisioning_rejected` |
| SAML ACS | `400`，`provisioning_rejected` |
| OIDC 回调 | `400`，`provisioning_rejected` |
| SCIM 创建（`POST /scim/v2/Users`），客户端范围 | SCIM `400`，`scimType: invalidValue` |
| SCIM，组织范围 | 参见[组织准入](#organization-admission) |

回滚会按以下顺序删除这次创建为该用户生成的所有内容：用户的预配记录、这次创建设置的 SCIM 外部 ID 索引条目（只有 SCIM 创建才会设置），以及用户本身。之后再次发送的请求发现第一次什么都没留下，因此会成功。每一项删除都独立执行，绝不使用请求的取消令牌，因此客户端断开连接不会让用户只被删除一半。某一项删除失败不会阻止其他项；全部尝试完毕后，失败会一并抛出，因此调用方绝不会报告一次并未真正发生的回滚（此时表中的响应不会发送）。待履行的删除不属于回滚的一部分：它们描述的是仍需从下游应用中执行的删除，会比用户存在得更久。

每个调用方保留自己的响应，如表中所示；共用的只是删除这一步。

## 组织准入 {#organization-admission}

当组织的[目录](scim#organization-scoped-scim)使某人成为 `active` 成员，或开启其已关闭的账户时，会先询问每一个预配应用。姓名、角色或组的更改、停用以及 `DELETE` 不会询问。

这是一次与其他事务一样的事务，但有以下区别：

- 每个已配置的应用都会被询问，已经持有此人的应用也不例外。
- `/try` 中的 `organizationId` 是正在加入的组织，无论账户自身的值是什么。
- **对于你在该组织中已经计入的人，请批准其 `/try`，且不要占用第二个席位。**
- **`/cancel` 必须撤销该事务的 `/try`，也必须撤销其 `/confirm`。**已经持有此人的应用永远不会收到 `DELETE`（参见[用户已有的应用](#apps-the-user-already-had)）。
- 正文无法读取的 `2xx` 响应是失败，而不是批准。空正文表示批准。
- 响应中的 `organizationId` 会被忽略。`customAttributes` 和 `emailVerified` 会被合并，如果准入失败则再移除。
- 成员资格在所有应用都确认之后写入。如果写入失败，会像确认失败一样对应用进行补偿。

| 结果 | SCIM 响应 |
|---|---|
| 某个应用回应 `"approved": false` | `400 invalidValue`，附带应用的 `reason` |
| 任何其他失败 | `503`；请求可以重新发送 |

两种情况下都不会放任何人进入，为该请求创建的账户会被删除。

**你自己的编排器。**`IProvisioningOrchestrator.ProvisionOrganizationMemberAsync(user, organizationId, commit, ct)` 有一个默认实现：先运行 `ReprovisionAsync`，再运行 `commit`。现有实现仍可编译，但它的应用不会被告知组织，并且在 `commit` 失败时仍占着席位。如果某个应用要计算席位，请重写该方法。只有在每个应用都同意之后才运行 `commit`。要返回带应用原因的 `400`，请抛出 `Refused = true` 的 `ProvisioningException`；任何其他失败都是 `503`。

## 组回调 {#group-callbacks}

启用了 `ReceiveGroups` 的应用，会就目录对组织的 [SCIM 组](scim#groups)所做的每一项更改被询问，并且可以拒绝。客户端范围令牌的组不会发送。调用依次为 `POST {CallbackUrl}/groups/try`，然后是 `/groups/confirm` 或 `/groups/cancel`，带有 `Authorization: Bearer {ApiKey}`。

一个为 `Design team` 的每个成员在许可证池中分配席位的设计工具，会在 `/groups/try` 上收到：

```json
{
  "transactionId": "a1b2c3d4...",
  "organizationId": "org_acme",
  "change": "upsert",
  "group": { "id": "group-id", "externalId": "directory-group-id", "displayName": "Design team" },
  "addMembers": ["user-id-1", "user-id-2"],
  "removeMembers": []
}
```

`change` 为 `upsert` 或 `delete`。组没有 `externalId` 时省略该字段。删除时，`removeMembers` 列出该组的成员。`/groups/confirm` 的正文相同，其中的成员为实际写入的结果。`/groups/cancel` 的正文为：

```json
{ "transactionId": "a1b2c3d4...", "organizationId": "org_acme" }
```

对 `/groups/try` 的响应：

| 状态 | 正文 | 含义 |
|---|---|---|
| `2xx` | 空，或 `{ "approved": true }` | 同意。 |
| `2xx` | `{ "approved": false, "reason": "..." }` | 拒绝该更改。 |
| `2xx` | `{ "refusedMembers": [{ "userId": "user-id-2", "reason": "No place left" }] }` | 除这些人外同意。 |
| `2xx` | 无法读取的正文 | 失败。 |
| 非 2xx | 任意 | 失败。 |

- 顺序是：每个应用的 `/groups/try`，然后写入组，然后每个应用的 `/groups/confirm`。
- 对目录而言，拒绝是 `400 invalidValue`，附带 `reason`。已经同意的应用会收到 `/groups/cancel`。
- `refusedMembers` 只对 `addMembers` 或 `removeMembers` 中的人有效。对于 `PATCH`，更改的其余部分照常执行，之后响应为 `400`。对于 `POST`、`PUT` 和 `DELETE`，整个更改被拒绝。
- 失败时，组保持原样，响应为 `503`；目录会重新发送请求。`/groups/cancel` 必须撤销该事务的 `/groups/try` 或 `/groups/confirm`。
- 如果在询问应用期间组发生了变化，使更改超出了应用已同意的范围，会用新的 `transactionId` 再次询问。三轮之后响应为 `503`。
- `/groups/try` 等待 `TryTimeoutSeconds`；确认和取消等待 10 秒。失败的取消会再发送一次，因此请自行让未确认的记录过期。

离开组织或被暂停的人不会在这里发送。[组织事件](organizations#organization-events) `organization.member.removed` 和 `organization.member.suspended` 是唯一的通知。

## 自定义应用解析 {#custom-app-resolution}

库会为你选择应用来源：

- 如果注册了 `IProvisioningAppStore`（Azure Table、AWS 和 SQL 提供程序都会注册），应用来自该存储（`StoreProvisioningAppProvider`），并通过下面的管理 API 进行管理。
- 否则从 `ProvisioningApps` 配置节读取（`ConfigProvisioningAppProvider`）。

在 `AddAuthagonal` 之前注册你自己的 `IProvisioningAppProvider`，即可用其他方式解析应用，例如按租户解析；只有在尚未注册任何实现时，库才会添加默认实现：

```csharp
builder.Services.AddSingleton<IProvisioningAppProvider, MyAppProvider>();
builder.Services.AddAuthagonal(builder.Configuration);
```

该提供程序返回应用列表及其回调 URL。`TccProvisioningOrchestrator` 会对每个应用调用 Try/Confirm/Cancel。

> **默认情况下，`CallbackUrl` 必须是可公开路由的。** Authagonal 在写入时以及每次发起请求时都会校验它，拒绝回环、RFC1918、链路本地以及 `.internal`/`.local` 目标（预配回调是由服务器获取的 URL）。在你自己网络内部运行的预配应用是受支持的部署方式：请在 [`Auth:AllowedInternalTargets`](configuration#outbound-fetches-ssrf-guard) 中列出它。

### 管理 API {#admin-api}

存储中的应用在 `/api/v1/provisioning/apps` 下管理（策略 `IdentityAdmin`；每次更改都会被审计）：

| 路由 | 行为 |
|---|---|
| `GET /` | `{ "apps": [{ "appId", "name", "callbackUrl", "hasApiKey", "tryTimeoutSeconds", "receiveGroups" }], "limit": n }`。API 密钥永远不会返回，只返回 `hasApiKey`。`limit` 是应用配额，没有配额时为 null。 |
| `POST /` | 创建。`name` 和 `callbackUrl` 为必填；`apiKey`、`tryTimeoutSeconds` 和 `receiveGroups`（默认 `false`）为可选。会生成一个 12 个字符的 `appId`。超出配额时返回 `400 provisioning_app_limit`。 |
| `PUT /{appId}` | 替换 `name`、`callbackUrl` 和 `tryTimeoutSeconds`（`name` 和 `callbackUrl` 仍为必填）。省略 `apiKey` 或将其设为 null 会保留原密钥；空字符串则清除它。省略 `receiveGroups` 时保持不变。未知应用返回 `404 app_not_found`。 |
| `DELETE /{appId}` | `{ "removed": true }`。 |
| `POST /{appId}/test` | 使用固定的测试用户（`test-user`、`test@example.com`）向该应用发送一次 Try，超时为 10 秒。返回 `{ "success", "statusCode", "body" }`（正文截断为 1000 个字符）。连接失败时返回 `success: false, statusCode: 0`，而不是错误状态码。 |

`callbackUrl` 必须是指向外部主机的绝对 `http` 或 `https` URL，如上所述。`tryTimeoutSeconds` 会被限制在 5 到 300 秒之间。客户端在 `provisioningApps` 中列出的就是 `appId`。

## 取消预配 {#deprovisioning}

当通过管理 API（`DELETE /api/v1/profile/{userId}`）删除用户，或客户端范围的令牌通过 SCIM（`DELETE /scim/v2/Users/{id}`，一种停用用户的软删除）取消预配用户时，Authagonal 会对该用户被预配到的每个应用调用 `DELETE {CallbackUrl}/users/{userId}`，超时为 10 秒，并删除预配记录。这是尽力而为的：失败会被记录，但不会阻止删除。已不再配置的应用会被跳过并记录警告。

[组织范围](scim#organization-scoped-scim)的 SCIM `DELETE` 不调用任何应用：它结束的是一个成员资格，由组织事件 `organization.member.removed` 告知。

`IProvisioningOrchestrator` 上的 `ReprovisionAsync` 会对每个应用重新运行 Try 和 Confirm，即使用户已经被预配过。库会在认领无密码账户时使用它（参见[升级用户](user-upgrade)）；普通的重新登录从不使用。

## 实现上游端点 {#implementing-the-upstream-endpoints}

### 最简示例（Node.js/Express） {#minimal-example-nodejsexpress}

```javascript
const pending = new Map(); // transactionId → user data

app.post('/provisioning/try', (req, res) => {
  const { transactionId, userId, email } = req.body;

  // Your business logic: can this user be provisioned?
  if (!isAllowed(email)) {
    return res.json({ approved: false, reason: 'Domain not allowed' });
  }

  // Store pending record with TTL
  pending.set(transactionId, { userId, email, createdAt: Date.now() });

  res.json({ approved: true });
});

app.post('/provisioning/confirm', (req, res) => {
  const { transactionId } = req.body;
  const data = pending.get(transactionId);

  if (data) {
    createUser(data); // Promote to real record
    pending.delete(transactionId);
  }

  res.sendStatus(200);
});

app.post('/provisioning/cancel', (req, res) => {
  pending.delete(req.body.transactionId);
  res.sendStatus(200);
});

// Cleanup unconfirmed records older than 1 hour
setInterval(() => {
  const cutoff = Date.now() - 3600000;
  for (const [id, data] of pending) {
    if (data.createdAt < cutoff) pending.delete(id);
  }
}, 600000);
```
