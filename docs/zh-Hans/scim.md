---
layout: default
title: SCIM 2.0 预配
locale: zh-Hans
nav_order: 13
---

# SCIM 2.0 预配

Authagonal 支持 SCIM 2.0（System for Cross-domain Identity Management，跨域身份管理系统），用于从 Microsoft Entra ID、Okta、OneLogin 等企业身份提供方自动预配用户。

## 概述 {#overview}

SCIM 是一种入站预配协议：由你的身份提供方将用户和组的变更推送到 Authagonal。它与现有的 TCC（Try-Confirm-Cancel）出站预配互为补充，后者负责将用户推送到下游应用。

**支持的操作：**
- 用户 CRUD（创建、读取、更新，以及删除：软停用，或在[组织范围](#organization-scoped-scim)中从组织移除）
- 组 CRUD 及成员管理
- 过滤（对 `userName`、`externalId`、`displayName` 使用 `eq` 和 `co` 运算符）
- 分页：用户和组都使用基于游标的分页（`cursor`/`nextCursor`）；为兼容现有客户端，组以及组织范围的用户仍接受 `startIndex`，但不对外公布
- 用于部分更新的 PATCH（包括 `active=false` 停用）
- 在令牌签发时解析组到角色的映射

**不支持：**批量操作、排序、ETag、通过 SCIM 管理密码。

令牌限定在其 SCIM 客户端范围内：由某个客户端创建的用户或组，对其他任何客户端都不可见（404）。[组织范围](#organization-scoped-scim)的凭据则限定在一个组织范围内。

## 生成 SCIM 令牌 {#generating-a-scim-token}

SCIM 端点使用静态 Bearer 令牌，或[外部颁发者](#external-issuers)的令牌进行身份验证。通过 Admin API 生成令牌：

```http
POST /api/v1/scim/tokens
Authorization: Bearer {admin-token}
Content-Type: application/json

{
  "clientId": "your-client-id",
  "description": "Entra ID SCIM token",
  "expiresInDays": 365,
  "organizationId": "org_acme",
  "allowedEmailDomains": ["acme.example", "acme-eu.example"]
}
```

响应中**仅此一次**包含原始令牌。令牌以 SHA-256 哈希形式存储，之后无法找回，因此请妥善保存：

```json
{
  "tokenId": "abc123",
  "clientId": "your-client-id",
  "token": "base64-encoded-token",
  "description": "Entra ID SCIM token",
  "createdAt": "2024-01-01T00:00:00Z",
  "expiresAt": "2025-01-01T00:00:00Z",
  "organizationId": "org_acme",
  "allowedEmailDomains": ["acme.example", "acme-eu.example"]
}
```

省略 `expiresInDays`（或传入 `0`）即可得到永不过期的令牌。

### 为连接器的用户标记组织 {#tagging-a-connectors-users-with-an-organization}

`organizationId` 是可选的。设置后，通过该令牌预配的每个用户在写入时都会带上该
`OrganizationId`，并在其令牌中以 `org_id` 声明发出。SCIM 没有办法让连接器
说明它正在同步的是你的哪个客户：核心 SCIM 没有定义组织属性，而
企业扩展也未实现（参见下文的*架构支持*）。将组织绑定到凭据上，
无需为每个客户各建一个 OAuth 客户端就能解决这个问题。

如果省略，用户就不会被标记，这也是该功能出现之前所有令牌的行为。系统绝不会
从客户端 ID 推导出任何组织。

两条规则：

- **仅在创建时生效。**之后通过带有不同标记的令牌进行同步，不会重新标记已有的账户。
- **它先于预配执行。**TCC `/try` 响应只会填充仍为空的组织
  （参见[预配](provisioning.md)），因此凭据上的显式绑定优先；并且 `/try` 载荷
  会携带绑定的值，以便下游应用知道这次同步来自哪个客户。

当 `organizationId` 指向一个已存在的[组织](organizations)时，创建操作还会写入该组织的一条 `active` 成员资格（不带角色），并审计 `scim.organization_member_added`，这样该用户之后就不会被组织的成员资格检查拒绝签发令牌。如果 ID 不指向任何组织，则仍只是一个单纯的 `org_id` 标记，这与组织功能出现之前签发的令牌行为一致。与标记一样，成员资格也只在创建时写入。

> **标记不等于隔离。**所有权按**客户端**而不是按令牌来强制执行。针对同一客户端
> 签发的两个令牌是同一个身份、两个密钥，每一个都可以读取、重命名、停用和
> 删除另一个创建的内容。如果所有令牌都由同一方持有，这没有问题。如果互不信任的
> 多个连接器各自持有令牌，请为它们各分配一个客户端，并保持令牌为客户端范围。
> [组织范围](#organization-scoped-scim)的令牌只有在分属不同组织时才能隔离连接器：同一组织的两个令牌共享所有成员和组，
> 无论各自是针对哪个客户端签发的。

### 限定连接器可以创建哪些身份 {#bounding-which-identities-a-connector-may-create}

`allowedEmailDomains` 是唯一能控制 SCIM 凭据可以预配**哪些**用户的手段。请设置它。

省略它会得到一个不受限制的令牌，而“不受限制”的范围比听起来更大。客户端范围的令牌创建的用户在写入时
带有 `EmailConfirmed = true`（从那一刻起，该地址即被视为已证明），因此不受限制的
连接器可以把 `ceo@some-other-company.example` 创建为一个预先验证的账户。当真正的
所有者之后通过联合登录时，一个没有任何现有外部登录的记录会被接管而不是被
拒绝，于是他们的登录会绑定到这个账户上；又因为 `ScimProvisionedByClientId` 仍然指向
创建它的连接器，该连接器对此对象保有完全的所有权：它可以读取个人资料、重命名
`userName`、停用账户（这会撤销所有授权），或者删除账户，删除会清除该用户的通行密钥和
组成员资格，并为该行写入墓碑，使该域名合法的连接器在每个
操作上都得到 404。

省略该字段的令牌会在签发时记录一条警告，其中注明令牌 ID。

请提供裸域名（`acme.example`，而不是 `@acme.example`，也不是一个邮箱地址）。永远不可能匹配的值会
被拒绝而不是保存，因为一个什么都不允许的限定，看起来与一个配置错误的连接器毫无二致。

运维人员也可以在配置中设置限定：

```json
{
  "Scim": {
    "Clients": {
      "your-client-id": { "AllowedEmailDomains": ["acme.example"] }
    }
  }
}
```

两者取**交集**，任一来源的空列表都表示“此来源不施加限定”。因此两者都
为空时不受限制；只设置其中一个时，就单独应用那一个；两者都设置时，只有同时出现在两者中的域名才
被允许：签发令牌可以收窄运维人员配置的限定，但永远不能放宽它。
如果两者都已设置但没有任何相同的域名，该令牌不允许任何地址，并且签发此类令牌会以 `400 invalid_request` 被拒绝。（配置的限定发生变化后，先前签发的令牌只有在它带有自己的限定、且该限定与新限定没有任何相同域名时，才会对任何地址都被拒绝；否则它仍然有效：两者都设置时适用于两者都允许的域名，只设置了其中一个时适用于该限定。）

创建、`PUT` 和 `PATCH` 都同样执行该检查，因此重命名无法把账户移到凭据
不允许预配的域名中。

### 列出令牌 {#listing-tokens}

```http
GET /api/v1/scim/tokens?clientId=your-client-id
Authorization: Bearer {admin-token}
```

### 撤销令牌 {#revoking-a-token}

```http
DELETE /api/v1/scim/tokens/{tokenId}?clientId=your-client-id
Authorization: Bearer {admin-token}
```

## 配置你的身份提供方 {#configuring-your-identity-provider}

### 租户 URL {#tenant-url}

```
https://your-authagonal-instance/scim/v2
```

### 身份验证 {#authentication}

使用 **OAuth Bearer Token**，填入上面生成的令牌，或接受身份提供方自己的令牌（参见[外部颁发者](#external-issuers)）。

### Microsoft Entra ID {#microsoft-entra-id}

1. 在 Azure 门户中，进入 **Enterprise Applications** > 你的应用 > **Provisioning**
2. 将 Provisioning Mode 设置为 **Automatic**
3. 输入 Tenant URL：`https://your-instance/scim/v2`
4. 输入 Secret Token：生成步骤中得到的原始令牌
5. 点击 **Test Connection** 进行验证
6. 配置属性映射（见下文）

### Okta {#okta}

1. 在 Okta 管理控制台中，进入 **Applications** > 你的应用 > **Provisioning**
2. 启用 **SCIM connector**
3. 设置 Base URL：`https://your-instance/scim/v2`
4. 设置 Authentication Mode：**HTTP Header**
5. 输入 Bearer 令牌

### OneLogin {#onelogin}

1. 在 OneLogin 管理后台中，进入 **Applications** > 你的应用 > **Provisioning**
2. 启用预配
3. 设置 SCIM Base URL：`https://your-instance/scim/v2`
4. 设置 SCIM Bearer Token

## SCIM 端点 {#scim-endpoints}

| 方法 | 路径 | 说明 |
|--------|------|-------------|
| GET | `/scim/v2/Users` | 列出/过滤用户 |
| GET | `/scim/v2/Users/{id}` | 获取用户 |
| POST | `/scim/v2/Users` | 创建用户 |
| PUT | `/scim/v2/Users/{id}` | 替换用户 |
| PATCH | `/scim/v2/Users/{id}` | 部分更新 |
| DELETE | `/scim/v2/Users/{id}` | 写入墓碑（停用；之后的 GET 返回 404）。在组织范围中则移除该成员 |
| GET | `/scim/v2/Groups` | 列出/过滤组 |
| GET | `/scim/v2/Groups/{id}` | 获取组 |
| POST | `/scim/v2/Groups` | 创建组 |
| PUT | `/scim/v2/Groups/{id}` | 替换组 |
| PATCH | `/scim/v2/Groups/{id}` | 添加/移除成员 |
| DELETE | `/scim/v2/Groups/{id}` | 删除组 |
| GET | `/scim/v2/ServiceProviderConfig` | 能力说明 |
| GET | `/scim/v2/Schemas` | 架构定义 |
| GET | `/scim/v2/ResourceTypes` | 资源类型 |

每个端点也都映射了不带 `/v2` 段的版本（例如 `/scim/Users`），以兼容会自行追加路径的身份提供方。发现端点（`ServiceProviderConfig`、`Schemas`、`ResourceTypes`，以及返回 ServiceProviderConfig 的裸 `/scim/` 和 `/scim/v2/` 基础 URL）允许匿名访问；其余所有端点都需要 SCIM Bearer 令牌。

用户和组端点按每个 SCIM 客户端（组织范围时按每个组织）每分钟 200 个请求进行限流；超出的请求会收到状态为 `429` 的 SCIM 错误。

## 属性映射 {#attribute-mapping}

### 用户属性 {#user-attributes}

| SCIM 属性 | Authagonal 字段 |
|---------------|------------------|
| `userName` | `Email` |
| `name.givenName` | `FirstName` |
| `name.familyName` | `LastName` |
| `displayName` | `FirstName LastName` |
| `emails[type eq "work"].value` | `Email` |
| `active` | `IsActive` |
| `externalId` | `ExternalId` |
| `preferredLanguage`（没有时退回使用 `locale`） | `Locale` |

### 组属性 {#group-attributes}

| SCIM 属性 | Authagonal 字段 |
|---------------|------------------|
| `displayName` | `DisplayName` |
| `externalId` | `ExternalId` |
| `members` | `MemberUserIds` |

### 架构支持 {#schema-support}

仅支持核心 SCIM 2.0 的 `User` 和 `Group`（RFC 7643）。上面的表格就是完整的支持集合。

**企业用户扩展未实现**，因此 `employeeNumber`、`costCenter`、`organization`、
`division`、`department` 和 `manager` 会被接受但忽略，不会保存；创建、替换和
PATCH 都是如此。Entra 和 Okta 的默认属性映射中包含其中几项，因此使用现成的连接器
无需删除这些映射。（在 0.27.0 之前，携带其中任何一项的 PATCH 会被**整个**拒绝，返回
`400 invalidPath`，导致每次增量同步都失败，而创建却能成功；并且可能让一次
`active: false` 的取消预配因为一个无关属性而被搁置。）

这项放宽是有限度的：拼写错误的**核心**路径（例如 `name.givenNam`）对客户端范围的令牌仍然返回 `400`，
只读属性（`id`、`meta`、`groups`）仍会因 `mutability` 而被拒绝。

不带 `path` 的 PATCH 操作会应用其 `value` 中出现的上述所有属性，包括 `emails`（在未给出 `userName` 时）、`displayName`（在 `name.givenName` 和 `name.familyName` 均未给出时）以及以 `name.givenName` 形式书写的名称。这类值中服务器不认识的属性（包括拼写错误的属性）会被忽略：值的其余部分照常应用，响应为 `200`。而在 `path` 中指定拼写错误或未知的核心属性则返回 `400 invalidPath`，但组织范围令牌下的用户除外，此时它同样被忽略。在不带 `path` 的 `add` 中，只有当 `emails` 条目为主地址、类型为 `work` 或未指定类型时，才会更改账户的地址；其他地址不会改变账户地址。未给出任何地址的 `emails` 值（空字符串或空数组，或 `value` 缺失、为 `null` 或为空的条目）不会改变地址，操作的其余部分照常应用。字符串属性（`userName`、`externalId`、姓名各部分、`displayName`、`preferredLanguage`、`locale`）的值不是字符串，`emails` 既不是字符串也不是数组，`emails` 条目不是对象，或 `emails` 条目的 `value` 为其他类型时，无论是否带 `path`，都会以 400 `invalidValue` 拒绝。`null` 的处理不同：对 `emails` 或字符串属性，在不带 `path` 的操作中会被忽略，而用 `path` 指定该属性时会以 400 拒绝。`active` 为 `null` 时，两种形式都会以 400 拒绝。组的 `members` 只能由 `path` 指定它的操作来更改，此时不是对象的条目会以 400 `invalidValue` 拒绝。

注意，企业扩展的 `organization` 属性**不会**成为用户的 `org_id`。该值
由客户自己的身份提供方声明，而上文的凭据绑定由
运维人员设置；请改用令牌上的 `organizationId`。

## 行为细节 {#behavior-details}

这里的用户创建和停用是客户端范围令牌的行为。另一种凭据参见[组织范围的 SCIM](#organization-scoped-scim)。

### 用户创建 {#user-creation}
- 通过 SCIM 预配的用户在创建时带有 `EmailConfirmed = true`（仅 SSO，无密码）。
- `ScimProvisionedByClientId` 字段记录是哪个 SCIM 客户端创建了该用户。
- 如果客户端配置了 `ProvisioningApps`，会自动触发 TCC 预配。如果预配拒绝了该用户，SCIM 创建会被回滚，响应为 SCIM `400`，带有 `scimType: invalidValue` 和一条固定消息（有意不把下游应用自己的文本回显给 SCIM 客户端）。
- 创建一个 `userName` 或 `externalId` 已存在的用户会返回 SCIM `409` 冲突。通过 PUT 或 PATCH 修改邮箱时，也以同样的方式检查冲突。地址变更后，账户还要等新地址[得到证明](#a-change-of-address)才会重新打开。
- `externalId` 索引在账户之后写入。中途停止的请求重新发送即可完成：`PUT` 或 `PATCH` 照常完成，`POST` 虽然仍对 `userName` 返回 `409`，但同样会完成。如果在检查与该写入之间另一个账户占用了这个 `externalId`，响应为 `409`，账户会在任何授权被撤销、任何钩子运行或任何审计条目写入之前恢复原状。未改变 `externalId` 的请求不会因它而被拒绝：如果它的索引行已丢失，而另一个账户恰好在此刻占用了它，请求照常执行，索引仍归另一个账户。使账户处于停用状态的 `PUT` 或 `PATCH` 会撤销其授权，即使该账户此前已经停用。按 `externalId eq` 过滤的 `GET` 只在该索引与账户一致时才返回结果。如果是 SCIM 以外的操作（例如重新运行迁移）修改了账户的 `externalId`，则无论按旧值还是新值都查不到任何内容，直到发送新值的 `PUT` 或任意一次 `PATCH` 写入索引。

### 用户停用 {#user-deactivation}
- `DELETE /scim/v2/Users/{id}` 会为资源**写入墓碑**：停用该用户，保留本地记录，并标记 `ScimDeletedAt`。之后的 `GET /scim/v2/Users/{id}` 会返回 **404**，这是 RFC 7644 §3.6 的要求（“the service provider MUST return a 404 for all operations associated with the previously deleted resource”）。不要通过回读资源并期望得到 `active: false` 来确认取消预配。读取返回 404，这本身就代表成功。
- 记录被保留而不是被抹除，以便重新入职的员工可以被重新创建：墓碑会释放新资源所需的 `userName`/`externalId`，而本地账户、其审计历史和组成员资格都会保留下来。
- 带 `active = false` 的 `PATCH` 同样会停用用户。
- 已停用的用户无法通过密码、SAML 或 OIDC 登录。
- 停用时会撤销所有授权（刷新令牌、会话）。
- 下游应用的取消预配只由 `DELETE` 触发；`PATCH` 停用会撤销授权，但不会触及下游应用。
- 删除账户本身（管理 API、清除）会移除与其绑定的 `externalId` 索引行，因此该 `externalId` 可以再次使用。

### 过滤 {#filtering}
支持 RFC 7644 §3.4.2.2 的完整过滤器语法。

**运算符：**`eq`、`ne`、`co`、`sw`、`ew`、`gt`、`ge`、`lt`、`le` 以及 `pr`（存在性）。
**逻辑运算：**`and`、`or`、`not (...)`，支持括号分组。`and` 的优先级高于 `or`。
**路径：**子属性（`name.givenName`）、多值属性（`emails.value`）、值路径（`emails[type eq "work"].value`）以及带 URN 前缀的名称（`urn:ietf:params:scim:schemas:core:2.0:User:userName`）。

```
userName eq "user@example.com"
userName sw "sales-" and active eq true
emails[type eq "work"].value co "@acme.com"
not (title pr)
meta.lastModified gt "2026-01-01T00:00:00Z"
```

语义遵循 RFC：字符串比较不区分大小写；多值属性只要有任一元素匹配即视为匹配；属性不存在时，除 `ne` 外的所有比较都为假。不是有效 SCIM 过滤器的输入会以 `400` 和 `scimType: invalidFilter` 拒绝，并指明问题所在。

**性能。**`userName eq` 和 `externalId eq`（Entra 和 Okta 在每次创建或更新之前发出的查询）通过索引点查询解析，而不是扫描列表，因此无论用户数量多少都能保持快速。其他所有过滤器都在分页遍历该客户端的用户时求值，且有边界：用户 PII 是静态加密的，只能通过盲索引搜索，因此更复杂的谓词无法下推到存储层。在游标分页下，只要存在 `nextCursor`，`totalResults` 就会被**省略**；当 `nextCursor` 不再出现时，它才是准确的总数。参见“分页”。

### 分页 {#pagination}
用户列表使用**游标分页**。`GET /scim/v2/Users` 的每一页都会在列表响应中返回一个 `nextCursor` 属性；将它作为 `?cursor=` 传回即可获取下一页。当 `nextCursor` 不存在时，列表即已完整。页面大小由 `count` 控制（默认 100，最大 200）。

对于客户端范围的令牌，在 Users 端点上请求大于 1 的 `startIndex` 会返回 `400` 错误，并引导你改用游标分页；不提供越过第一页的偏移分页。只要存在 `nextCursor`，`totalResults` 就会被**完全省略**，只有在最后一页才携带准确的总数。它有意不报告所返回页面的大小：曾有同步客户端读取 `totalResults`，发现它等于刚收到的资源数量，便断定自己已拿到整个目录，结果悄无声息地漏读了租户的数据。请以 `nextCursor` 驱动循环，永远不要以 `totalResults` 驱动，并把缺失的 `totalResults` 视为“尚未知晓”，而不是零。

**组列表同样使用游标分页。**`GET /scim/v2/Groups` 无论是否带过滤器都会返回 `nextCursor`；
以同样的方式跟随它即可。为兼容已在使用的客户端，Groups 仍接受 `startIndex`，
但它**不会**在 `ServiceProviderConfig` 中公布，也不应依赖它：`pagination.index` 是
对整个提供方的声明，而不是针对某一个集合，而 `/Users` 不支持它，所以唯一处处
成立的值是 `false`。请使用游标，它在两者上都可用。

带过滤器的组列表按有限窗口扫描，而不是把整个租户都加载出来，因此它可能在后面
仍有匹配项时返回一个空页。出现这种情况时，它会返回 `nextCursor` 并**省略**
`totalResults`：带游标的空页表示“继续”，不带游标的空页则表示过滤后的集合确实为空。
不要把第一个空页当作集合的末尾。

在两个集合上，`count=0` 都会返回 `totalResults` 而不返回任何资源（RFC 7644 §3.4.2.4），负数的
`count` 会以 `400` 拒绝，而不是被截取到有效范围。

### 通过 PATCH 管理组成员 {#group-membership-via-patch}
`PATCH /scim/v2/Groups/{id}` 接受主流身份提供方实际发送的各种成员资格格式：

- **添加成员：**`op: "add"`，`path: "members"`，值为由 `{ "value": "user-id" }` 对象组成的数组。重复项会被忽略。
- **替换成员：**`op: "replace"`，`path: "members"`，用提供的数组替换全部成员。
- **移除特定成员（值数组）：**`op: "remove"`，`path: "members"`，值为要移除的成员 ID 数组（Entra ID 发送的格式）。
- **移除特定成员（路径过滤器）：**`op: "remove"`，`path: 'members[value eq "user-id"]'`，ID 携带在路径过滤器中，不带值（Okta 在取消预配时发送的格式）。
- **移除所有成员：**`op: "remove"`，`path: "members"` 且不带值，会清空该组。

不是数组的 `members` 值会以 `400 invalidValue` 拒绝。

对在请求应用过程中被删除的组执行 `PUT` 或 `PATCH` 返回 `404`，不会让该组复活。

### 组到角色的映射 {#group-to-role-mapping}
SCIM 组的成员资格可以授予应用角色。映射按每个（组，角色）对一行存储，一个组可以授予多个角色。映射在**令牌签发时**解析：用户的有效角色等于其直接分配的角色加上其所属的每个已映射组的角色，因此添加或移除组成员会在下一个令牌中生效，而无需修改用户记录。映射存储为空时不产生任何作用。

映射通过 `IScimGroupRoleMappingStore` 持久化（由 Azure 和 AWS 存储提供程序实现；否则注册一个内存中的默认实现），并由托管应用自己的管理界面管理，而不是通过 SCIM API 本身。

此外，启用了 `IncludeGroupsInTokens` 的客户端还会在签发的令牌中以 `groups` 声明收到用户所属 SCIM 组的显示名称。

## 组织范围的 SCIM {#organization-scoped-scim}

组织范围的凭据为一个[组织](organizations)执行预配。它的用户是该组织的成员，它的组属于该组织。在本页其他位置，凡两种凭据有差别之处，正文描述的是客户端范围的令牌。

### 范围 {#scope}

| 凭据 | 创建方式 | 限定于 |
|---|---|---|
| `organizationScoped` 的库令牌 | `POST /api/v1/scim/tokens` | 它的 `organizationId` |
| 来自[外部颁发者](#external-issuers)的令牌 | 由身份提供方签名 | 持有其租户的组织 |

```json
{ "clientId": "your-client-id", "organizationId": "org_acme", "organizationScoped": true }
```

- 只有 `organizationScoped` 而没有 `organizationId` 会返回 `400 invalid_request`。不指向任何组织的 `organizationId` 返回 `400 unknown_organization`。
- 只带 `organizationId` 的令牌**不是**限定范围的。它会为自己创建的内容[打标记](#tagging-a-connectors-users-with-an-organization)，所有权仍按客户端划分。在 `organizationScoped` 出现之前创建的令牌不是限定范围的。
- 列出的每个令牌都会显示 `organizationScoped`。
- 限定到组织的令牌值以 `authagonal_org_` 开头，运行 v0.32.0 或更早版本的节点对它返回 `401`。

两种凭据看到的是其组织的同一批成员和同一批组，看不到任何其他组织的内容。客户端范围的令牌永远看不到组织范围的令牌创建的账户或组。

限定范围的库令牌仍然有它的 `clientId`，因此它的 `allowedEmailDomains` 和 `Scim:Clients:{clientId}:AllowedEmailDomains` 仍然约束 `userName` 和 `email`：超出这些域名的 `POST` 返回 `400`，`PUT` 或 `PATCH` 也不会把地址移到这些域名之外。外部颁发者的令牌没有这样的约束。

| 状态 | 条件 |
|---|---|
| `401` | 令牌未知、已撤销或已过期；其客户端不存在或已禁用；其组织已不存在；外部令牌未通过某项检查，或没有组织持有其租户 |
| `403` | 组织已禁用 |
| `429` | 一个组织的所有凭据合计，一分钟内超过 200 个请求 |
| `503` | 无法读取颁发者的密钥或某个存储；`Retry-After: 30` |

### 外部颁发者 {#external-issuers}

身份提供方可以发送它自己的访问令牌，而不是库令牌。在 `Scim:ExternalIssuers` 下列出你接受的颁发者。下面的配置接受 Microsoft Entra 的 v1 令牌：

```json
{
  "Scim": {
    "ExternalIssuers": [
      {
        "Name": "entra-v1",
        "MetadataAddress": "https://login.microsoftonline.com/common/.well-known/openid-configuration",
        "Issuer": "https://sts.windows.net/{tenantid}/",
        "Audiences": ["api://your-scim-application-id"],
        "TenantClaim": "tid",
        "RequiredClaims": { "appid": "the-provisioning-application-id" },
        "AllowDelegatedTokens": false
      }
    ]
  }
}
```

`Audiences` 和 `appid` 的值请从你的目录发送的令牌中获取。

| 键 | 含义 |
|---|---|
| `Name` | 必填，忽略大小写后唯一。组织的设置用它来指称该颁发者。 |
| `MetadataAddress` | 必填。指明签名密钥的 OpenID 元数据文档的 `https` 地址。 |
| `Issuer` | 必填。预期的 `iss`，其中 `{tenantid}` 恰好出现一次。 |
| `Audiences` | 至少一个。令牌必须携带其中之一。 |
| `TenantClaim` | 保存租户 ID 的声明。默认 `tid`。 |
| `RequiredClaims` | 令牌必须携带的声明，每个声明只允许一个值。 |
| `AllowDelegatedTokens` | 默认 `false`：为已登录用户签发的令牌（无论是访问令牌还是 ID 令牌）会被拒绝。 |

如果 `Scim:ExternalIssuers` 下有不完整的条目或拼写错误的键，宿主不会启动。

当以下条件全部满足时，令牌会被接受：

- 它由颁发者的某个密钥使用 `RS256`、`RS384`、`RS512`、`PS256`、`PS384`、`PS512`、`ES256`、`ES384` 或 `ES512` 签名；
- 它带有 `exp`，处于有效期内，并携带 `Audiences` 中的一个；
- `iss` 等于把 `{tenantid}` 替换为令牌自身租户声明后的 `Issuer`；
- 除非启用了 `AllowDelegatedTokens`，否则它没有 `scp`，并且表明自己是应用程序本身的令牌：它没有 `nonce`，并且要么标明 `idtyp: app`，要么指明了一个客户端（`appid`、`azp` 或 `client_id`）且它没有 `sub`、其 `sub` 就是该客户端，或者在令牌没有 `scope` 声明的情况下其 `sub` 等于其 `oid`。如果某个提供方的应用程序令牌两者都不符合，请启用 `AllowDelegatedTokens`，并配合只有该应用程序的令牌才携带的 `RequiredClaims`；
- `RequiredClaims` 中的每个声明都匹配。

请设置 `RequiredClaims`。如果不设置，任何能为某个组织所持有的租户取得此类令牌的应用都会被接受。

签名密钥缓存 `Cache:OidcDiscoveryCacheMinutes`。遇到未知的密钥 ID 会重新获取密钥，但 30 秒内最多一次。如果无法获取，缓存的密钥最长可继续使用 24 小时。

### 组织设置 {#organization-settings}

组织在 `/api/v1/organizations/{id}/scim` 处说明哪些租户属于它，以及它的目录中的名称如何映射到角色（路由和错误码见 [Admin API](admin-api#scim-settings)）：

```json
{
  "externalTenants": [{ "issuer": "entra-v1", "tenantId": "a-tenant-guid" }],
  "roleMap": { "OrgAdmin": ["Administrator"], "User": ["Member"] },
  "defaultRole": "Member",
  "groupRoles": { "Billing team": ["Auditor"] }
}
```

一个颁发者的一个租户只属于一个组织。更改在每个实例上从下一个 SCIM 请求起生效。

### 成员 {#members}

- `GET /scim/v2/Users` 列出组织的每一个成员，无论其以何种方式加入。当成员资格为 `active` 且账户未关闭时，`active` 为 `true`。
- 成员资格在 `scim` 中保存目录对此人的称呼：`userName`、`externalId` 和 `createdAccount`（账户由 SCIM 创建；目录删除此人后再重新创建时会保留该值）。[成员 API](admin-api#list-members) 会显示它。SCIM 中的 `userName` 就是该值，没有时为账户的邮箱。`refusedUserName` 是目录发送过但未被应用的名称（[修改人员](#changing-people)）。一旦某个请求更改了此人的 `roles`，`roleNames` 就会保存目录分配的名称：移除其中一个名称时，只会去掉其他已分配名称都未授予的角色。
- `userName eq` 先匹配该值，再匹配邮箱，然后匹配成员资格记住的被拒绝的 `userName`（`scim.refusedUserName`，见[修改人员](#changing-people)），忽略大小写。`externalId eq` 精确匹配该值。
- `startIndex` 和 `count` 可用（默认 100，最大 200；`count=0` 只返回总数），`cursor` 也可用。`totalResults` 始终是总数。

### 添加人员 {#adding-people}

当 `POST /scim/v2/Users` 创建了账户、添加了已有账户，或关联了目录此前从未指称过的成员时，返回 `201`。

- `userName` 是必需的。它的域名必须是本组织的[已验证域名](organizations#verified-domains-and-automatic-membership)，或没有其他组织验证过的子域名。否则返回 `400 invalidValue`。申领已[失效](organizations#re-checking-a-verified-domain)的域名不接纳任何新人，未单独验证过的子域名同样如此，因此尚不是本组织活动或已停用成员的用户同样返回 `400 invalidValue`，而目录尚未指明的成员会建立关联。该域名下的地址既不会被确认，也不能作为把别处账户纳入的理由。
- 账户的邮箱依次取主邮箱、工作邮箱，最后取 `userName`。上述针对 `userName` 的域名规则不适用于该地址：新账户的地址可以在组织的已验证域名之外，或位于已失效的域名下。
- 使用该邮箱的已有账户会加入。如果该账户不是成员、其邮箱不在本组织的域名内，且它不是为本组织创建的，则返回 `409 uniqueness`。目录已关联时被管理员移除的人可以重新添加。
- 邮箱从未确认过的已有账户，会在本组织目录首次关联它之前失去此前可用于登录它的一切：密码、第二因素、外部登录、会话和授权。如果以这种方式移除的公司登录发送的地址与账户的地址不同，此人下次通过它登录时既找不到该登录也找不到账户，会创建第二个账户（即时账户关闭时则以 `access_denied` 拒绝）。补救办法是[将标识符关联](admin-api#link-external-identity)到第一个账户（`POST /api/v1/profile/{userId}/identities`，使用第二个账户在 `externalLogins` 中列出的 `provider` 和 `providerKey`）。账户会记录它已被[接管](self-service-sso#adopting-an-account-that-never-confirmed-its-email)，因此删除一个以这种方式接管过的人再重新创建不会移除任何内容，重新添加在目录已关联期间被管理员移除的人也是如此。由早期版本关联的账户没有该记录：如果组织也没有记录（`DELETE` 删除了成员资格，或管理员在此版本之前移除或添加过此人），则下一次创建视为首次。被应用拒绝的创建不会改变任何内容。对于已受邀加入本组织但尚未接受的人，邀请链接仍然有效；但如果账户还持有一个由某次登录发放且未使用的改密令牌，则该令牌会被删除，邀请链接也随之失效，请重新发送邀请。
- 已经关联过的成员返回 `409`。本组织另一个成员已使用的 `userName` 或 `externalId` 也是如此。但停用该用户的 `PUT` 或 `PATCH` 例外(见下文)。
- 新账户的 `organizationId` 设置为该组织，除非其邮箱位于另一个组织的已验证域名内。只有当其邮箱位于组织的域名内，或某个预配应用回应 `emailVerified` 时，邮箱才会被确认。
- 对于位于另一个组织域名上的账户，本目录绝不会更改其姓名或邮箱，也不能将账户移到这样的地址。这样的人被删除后，再次添加会返回 `409`。
- 对被添加的人，省略 `active` 表示 `true`。它接受布尔值或字符串 `"True"` 和 `"False"`。

### 修改人员 {#changing-people}

对非成员执行 `PUT` 和 `PATCH` 返回 `404`。

- `active: false` 暂停成员资格；`active: true` 使其变为 `active`。
- 对尚不是活动或已停用成员的人员，通过 `PUT` 或 `PATCH` 设置 `active: true` 时，会按 `POST` 的要求检查账户当前的地址、成员资格保留的任何 `userName`（包括被拒绝的），以及请求给出的 `userName`：每一个都必须属于本组织已验证的域名（以最具体的已验证域名为准，因此由其他组织验证的子域名不属于本组织），为令牌自身的域名限制所允许，且其声明未[失效](organizations#re-checking-a-verified-domain)。否则与 `POST` 一样返回 `400 invalidValue`。这包括尚未接受邀请的受邀者，以及因一次未接纳任何人的加入而停留在停用状态的人。在其中某项检查拒绝该人员时停用此类人员，其仍属于从未被接纳的人，之后未提及 `active` 的 `POST` 会让其保持停用。之后通过 `PUT`，或对 `externalId`、`userName` 的 `PATCH` 进行链接，或再次被告知其处于停用状态，都不会改变这一点。因此，以本组织域名之外的地址受邀、之后又被目录链接的人员，目录无法启用：通过 `PUT` 或 `PATCH` 设置 `active: true` 返回 `400`，`POST` 返回 `409`。其本人接受邀请，或管理员将其设为活动后，才会成为活动状态。一旦目录停用了该人员，邀请便无法再接受，只有管理员能启用。`DELETE` 会移除成员资格：之后接受邀请不会再使其成为成员，`POST` 仍返回 `409`，需要由管理员重新添加。已停用但本身是成员的人（包括由目录创建或邀请、并在这些检查通过时停用的人）仍然是成员：即使其域名此后已失效，`active: true` 也会不经这些检查将其重新启用。这是有意为之：重新启用成员不是一次新的接纳。 在已失效的域名内更改地址会使新地址处于未确认状态，成员也不例外：参见[重新检查已验证的域名](organizations#re-checking-a-verified-domain)。
- `PUT` 会清除它省略的姓名、语言和 `externalId`；`PATCH` 则保留它们。两者都不会清除 `userName`，并且只有发送了 `roles` 时角色才会改变。
- `PATCH` 支持带或不带 `path` 的 `add` 和 `replace`、必须带 `path` 的 `remove`，也支持 `emails[type eq "work"].value` 这样的过滤路径。移除 `userName` 或 `active`，或写入 `id`、`meta` 或 `groups`，返回 `400 mutability`。
- 只有当旧的 `userName` 就是邮箱时，邮箱才会跟随新的 `userName`。如果此时地址不被移动（本人尚未接受邀请、域名认领已失效，或下面的其他规则或令牌自身的域名拒绝它），该 `userName` 也不会保存：响应显示先前的值，拒绝原因消除后发送的同一请求会移动地址。成员资格把被拒绝的名称记为 `scim.refusedUserName`，因此不保存 `externalId` 的目录仍能找到此人：`userName eq` 既匹配先前的值也匹配该名称，对该名称的 `POST`，或把另一位成员改成该名称，都返回 `409`。如果该名称是另一个账户的地址，则不会记住它；之后成为某个账户地址的名称也不再匹配：它属于那个人，用它发出 `POST` 会创建此人。当该名称被应用或目录发送了另一个名称时，它会被丢弃。如果请求同时给出新的 `userName` 和一个与之不同的新 `emails` 值，则即使地址保持不变，`userName` 也按发送的值保存；拒绝原因消除后发送的同一请求会把地址移到 `emails` 的值。确实移动了的地址必须[得到证明](#a-change-of-address)。
- 别人已经使用的 `userName`、`externalId` 或邮箱返回 `409`。例外是带有 `active: false` 的 `PUT` 或 `PATCH`:其他成员已占用的 `userName` 或 `externalId` 保持原样、不予应用,其他账户已占用或格式无效的邮箱也同样保持原样(不返回 `400 invalidValue`),请求的其余部分照常生效,响应显示实际存储的值。
- 对从未创建完成的人员设置 `active: true`，在其域名认领[已失效](organizations#re-checking-a-verified-domain)期间会像创建一样以 `400 invalidValue` 拒绝。
- 只要某人有未接受的邀请（无论来自本组织还是其他组织），其地址就不会被移动。会移动地址的请求既不写入姓名、语言，也不写入邮箱，响应显示已保存的内容。目录永远不会结束邀请：启用或停用此人、移除后再创建，邀请都保持未接受（结束邀请的方式见[邀请](organizations#invitations)）。

一个账户可以属于多个组织。只有当账户的邮箱以及新邮箱都在本组织的已验证域名内，或账户是 SCIM 为本组织创建的、两个邮箱都不在另一个组织的已验证域名内且没有其他组织拥有此人时，本组织才能写入**姓名、语言和邮箱**。否则这些更改会被接受但不应用，响应中显示的是账户现有的内容。`active`、`roles`、`userName` 和 `externalId` 仍然会应用。当账户现有邮箱所在域名的认领已[失效](organizations#re-checking-a-verified-domain)时，仅凭域名不会更改任何邮箱地址：只有当账户是 SCIM 为本组织创建的，才会写入新邮箱。

库不保存来自 SCIM 的企业属性、地址、电话号码或照片。这些属性以及库不保存的其他属性会被接受并忽略。

### 账户与 `active` {#accounts-and-active}

`Scim:DeactivateAccounts`（默认 `false`）决定目录是否还会关闭账户：

| 请求 | 关闭时 | 开启时，针对由该组织管理的账户 |
|---|---|---|
| `active: false` | 暂停成员资格 | 同时关闭账户 |
| `DELETE` | 移除成员资格 | 同时关闭账户 |
| `active: true`，或添加此人的 `POST` | 使成员资格变为 `active` | 同时重新开启已关闭的账户 |

已关闭的账户无法登录，其会话和授权会被撤销。**账户一旦关闭，此人在每个组织中都会停用。**账户永远不会被删除。

组织是否管理某个账户，由账户的**邮箱**决定，而不是它的 `userName`：

- 邮箱在本组织的已验证域名内：受管理；
- 邮箱在另一个组织的已验证域名内：不受管理，无论 `userName` 是什么；
- 邮箱不在任何已验证域名内：仅当账户是为本组织创建的（`createdAccount`，或账户的 `organizationId`）时才受管理。导入人员的宿主必须设置两者之一。

在域名认领已[失效](organizations#re-checking-a-verified-domain)期间，如果某个账户持有尚无人接受的本组织邀请，且该账户并非为该邀请而创建，则不受管理：它可能属于该域名的新持有者。

对于不受组织管理的账户，`active` 和 `DELETE` 只更改成员资格，两者都不会开启已关闭的账户。对于受组织管理的已关闭账户，无论是谁关闭的，组织都会开启。再次关闭该设置不会开启任何账户。客户端范围的令牌不受该设置影响。

`DELETE` 还会把此人从组织的组中移除，返回 `204`，重复执行时返回 `404`。与通过 API 移除一样，当账户的 `organizationId` 指向本组织、且账户邮箱位于本组织已验证的域名内时，它也会清空该字段。否则该值会保留，以便目录能够重新添加同一个人。如果该值，或者（对域名内的邮箱而言）`AllowAutoMembership`，仍会让此人进入组织，则成员资格不会被删除，而是保留为 [`removed`](organizations#granting-membership)：为此人签发的任何令牌都不带本组织，SCIM 和成员 API 不显示此人，登录也不会把此人重新加入。（关闭了 `RequireMembershipForTokens` 的组织仍会出现在明确请求它的请求结果中。）其他情况下成员资格会被删除；如果之后开启 `AllowAutoMembership`，或此人通过组织自己的 SSO 连接登录，他会再次成为成员。`DELETE` 不调用任何预配应用：应用通过 `organization.member.removed` [事件](organizations#organization-events)得知此事。

### 席位检查 {#seat-check}

当 `active` 使某人启用时（新成员、受邀或被暂停的成员，或重新开启已关闭的账户），会先询问每一个预配应用：参见[组织准入](provisioning#organization-admission)。拒绝返回 `400 invalidValue`，并附带应用给出的原因。任何其他失败返回 `503`，请求可以重新发送。

### 角色 {#roles}

组织范围的用户带有 `roles`。角色映射把目录中的名称转换为[组织角色](organizations#organization-scoped-roles)。宿主为所有组织设置默认值：

```json
{ "Scim": { "RoleMap": { "OrgAdmin": ["Administrator"], "User": ["Member"] }, "DefaultRole": "Member" } }
```

- 组织自己的 `roleMap` 会整个取代 `Scim:RoleMap`。它的 `defaultRole` 优先于 `Scim:DefaultRole`，两者都未设置时使用 `Member`。名称匹配忽略大小写。库不附带任何映射。
- 目录只管理映射中指明的角色和默认角色。其他任何角色（例如 `AccountOwner`）永远不会被添加或移除。
- 映射中没有指明的值会被忽略并记录日志。没有任何受管理角色的成员会获得默认角色。
- 响应中的 `roles` 按映射中的名称列出此人持有的角色。第一个标记为 `primary`。
- 按过滤器执行的 `remove` 接受 `roles[value eq "…"]` 或 `roles[primary eq "…"]`。其他任何过滤器均返回 `400 invalidFilter`。

### 组 {#groups}

- 组属于组织。该组织的所有组织范围凭据看到的是同一批组；任何其他组返回 `404`。
- 组的每个成员都必须是该组织的成员。`POST` 和 `PUT` 会以 `400 invalidValue` 整体拒绝，并指明每个被拒绝的成员。`PATCH` 会应用其余成员，然后返回 `400`。
- `externalId` 在组织内唯一。`Auth:MaxScimGroupsPerClient` 是一个组织最多可拥有的组数量（`403`），`Auth:MaxScimGroupMembers` 同样适用。
- 组织设置中的 `groupRoles` 把组的 `displayName`（忽略大小写）映射到角色。这些角色与成员的其他角色同样计数，但单独保存：参见[组织范围的角色](organizations#organization-scoped-roles)。SCIM 的 `roles` 不显示它们。
- 租户级的[组到角色的映射](#group-to-role-mapping)永远不会读取组织的组。
- 只有为某个组织向其 `active` 成员签发的令牌，其 `groups` 声明才会列出该组织的组。
- 启用了 `ReceiveGroups` 的应用会就每一项更改被询问：参见[组回调](provisioning#group-callbacks)。
- `503` 表示某个应用或存储失败。请重新发送请求。

### 审计与事件 {#audit-and-events}

库令牌的审计操作者是 `scim:{clientId}/token/{tokenId}`，外部令牌的是 `scim:organization:{orgId}`。操作有 `scim.organization_member_added`、`scim.organization_member_linked`、`scim.user_created`、`scim.user_replaced`、`scim.user_patched`、`scim.user_deleted`、`scim.group_created`、`scim.group_replaced`、`scim.group_patched` 和 `scim.group_deleted`，每一条都带有组织的 ID。

`IAuthHook` 会获知新账户和发生变更的账户，但从不获知删除。成员资格的变更会触发[组织事件](organizations#organization-events)。仅更改 `userName` 或 `externalId` 不会触发任何事件，被拒绝的请求也不会。

## 地址变更 {#a-change-of-address}

目录给某个人改名时发送的请求，和把账户交给另一个人时发送的请求是一样的。因此，一旦 SCIM 的 `PUT` 或 `PATCH` 给账户换了另一个邮箱地址，在新地址得到证明之前，账户原有的任何东西都打不开它。客户端范围的令牌是如此；组织的目录在它[可以写入地址](#changing-people)时也是如此。

仅改变字母大小写不算地址变更。如果在新地址尚未得到证明时，账户被改回最后一次得到证明的地址，它会像以前一样打开。已经结束的会话仍然是结束的。

如果使用客户端范围令牌的目录在分开的 `PATCH` 请求中，在 `userName` 里发送一个地址、在 `emails` 里发送另一个地址，账户的地址每次都会改变，而每次改变都会让该用户登出。

### 在地址得到证明之前 {#until-the-address-is-proven}

- 该用户会被登出。刷新令牌、授权码、设备代码和已经发出的链接不再可用。`/connect/authorize`、设备批准、给出同意、答复审批请求和更改第二因素会立即拒绝此前的会话。在其他地方，该会话会一直有效到下一次安全戳检查（`Auth:SecurityStampRevalidationMinutes`，默认 30），在那之前仍可读取会话和应用列表（`GET /api/auth/session`、`GET /api/auth/apps`）、读取和修改个人资料、列出和撤销同意与授权，列出审批请求，查询和拒绝设备代码，以及登出；如果启用了[服务器端会话](auth-api#sessions-self-service)，还可以列出并结束账户的会话（包括地址变更之后建立的会话），连同其刷新令牌。
- `/connect/userinfo` 以 `401` 拒绝此前的访问令牌，令牌交换在它作为 `subject_token` 时以 `invalid_grant` 拒绝它，[内省](auth-api#token-introspection-rfc-7662)返回 `active: false`。作为 `actor_token` 时，只检查它是否为调用客户端的有效令牌，因此此前的令牌会被接受，并且不会改变结果中的任何内容。自行校验访问令牌的 API 会一直接受它，直到过期。
- 在地址得到证明之前，内省对该账户的每一个令牌都返回 `active: false`，包括管理员在变更之后签发的令牌。
- 证明不会让任何东西恢复。证明之前的访问令牌或刷新令牌仍被拒绝，从地址变更时正在进行中的登录或设备批准兑换出的内容也一样。
- 正确的密码或通行密钥会得到 `403 address_changed`。错误密码得到的响应和以前一样。
- 账户已有的公司登录如果不能证明该地址，会带着 [`error=address_changed`](auth-api#sign-in-rule-refusals) 返回。
- 如果密码重置[无法让人进入](#how-the-person-gets-back-in)，公司登录改为返回 `address_changed_contact_admin`，在不允许使用密码但仍允许通行密钥的登录规则下的通行密钥也是如此。那里的密码，以及被路由域名上或处于不允许通行密钥的规则下的通行密钥，得到的响应与任何账户一样；在只允许公司登录的规则下，该响应是 `403 sign_in_method_not_allowed`。登录应用显示新代码时不带重置链接。
- `EmailConfirmed` 和 `email_verified` 并不表示地址是否已得到证明。客户端范围的令牌做出的变更不改动它们。组织的目录只在新地址位于该组织已验证的域名中、且该认领未[失效](organizations#re-checking-a-verified-domain)时，才确认新地址。

### 用户如何重新进入 {#how-the-person-gets-back-in}

账户已有的公司登录，以及管理员的确认，会保留账户的登录方式，并再次撤销它的授权，但保留发到新地址的密码链接。

**使用账户已有的公司登录。** 通过它登录一次就会打开账户，账户保留其密码、通行密钥、第二因素和公司登录。提供方必须发送新地址，并且不得声明 `email_verified: false`。该域名不能被路由到其他连接。而且该连接必须是能够凭该地址[接管该账户](self-service-sso#domains-an-organization-has-verified)的连接，或是对该地址受信任的连接：它属于验证了该域名且认领未失效的组织；或者它不属于任何组织，并且要么在 `AllowedDomains` 中列出了该域名，要么没有任何组织验证过该域名。如果提供方按地址识别用户，走这条途径之后旧地址同样作为一个登录身份留在账户上：在该地址交给别人之前，请[移除它](#what-an-administrator-can-do)。

如果连接不属于任何组织且没有 `AllowedDomains`，而域名未经任何组织验证，这种证明就只是提供方的一面之词，即使提供方没有说明该地址是否已验证也是如此。如果提供方允许用户修改自己的地址，请为该连接设置 `AllowedDomains`（其他域名一律拒绝），或验证该域名（此后只有属于该组织或列出了该域名的连接才能在该域名上证明地址）。两者都无法阻止用户在连接受信任的域名内选用同事的地址，因此提供方必须是只有管理员才能修改地址的那一种。

**使用密码重置。** [忘记密码](auth-api#forgot-password)会把链接发到新地址，没有密码的账户也一样。如果新地址的域名被路由到某个连接，或[登录规则](organizations#sign-in-rules)不允许使用密码，密码重置就无法让人进入：在那里不能用密码登录，也不发送任何邮件。重置会先移除此前的密码、第二因素、通行密钥和公司登录，因此该用户需要重新设置它们。

**作为新的人。** 密码重置、用账户原来没有的公司登录方式首次登录，以及通过[注册认领](user-upgrade)的账户，都算作一个新的人：先移除账户原有的内容，然后账户才打开。如果密码重置无法让人进入，也不能通过注册来认领该账户。按地址识别用户的提供方（SAML 的 `emailAddress` NameID，或本身就是该地址的 `sub`）在地址变更后会发送一个新的登录身份，因此它的用户走的就是这条路。如果该连接不能接管账户，这次登录会以 `access_denied` 拒绝。

在以下情况下，公司登录无法让用户进入：

- 提供方发送的地址与账户的地址不同：仍是旧地址，或它一直发送的某个别名。请在任何密码重置之前以管理员身份确认该地址，因为密码重置会连公司登录一起移除。在被路由的域名上，这时确认就是重新进入的唯一途径。如果该公司登录不在账户上，确认也无济于事：此人从未使用过它，或者它已被管理员、密码重置或重新发送的邀请移除。如果连接会创建账户（`JitProvisioningEnabled`），此人登录时就会生成第二个空账户。之后使用相同标识符的登录也会打开这第二个账户，即使它们发送的是新地址。如果连接不创建账户，登录会以 `access_denied` 被拒绝。要让登录打开第一个账户，请把它关联到该账户（`POST /api/v1/profile/{userId}/identities`）：见下文的**合并第二个账户**。
- 连接的 `AllowedDomains` 没有列出新域名。在列出之前，登录会以 `access_denied` 拒绝，确认地址也不会改变这一点。
- 该用户同时属于另一个组织，而连接所属的组织尚未验证新域名，或该认领已经失效。请确认该地址，或在密码重置能让人进入时让用户重置密码。
- 提供方按地址识别用户，而该连接不能接管账户。新的标识符是一个新的登录身份，因此只做确认没有用；确认之后，没有密码的账户也收不到重置邮件了。如果密码重置能让人进入，请先重置；或者[关联新的标识符](admin-api#link-external-identity)（`POST /api/v1/profile/{userId}/identities`）。

### 管理员能做什么 {#what-an-administrator-can-do}

**确认地址**，前提是账户仍然属于同一个人。发送带 `emailConfirmed: true`、并在 `email` 中给出账户新地址的 `PUT /api/v1/profile`，账户已经显示为已确认时也一样。如果没有 `email` 或给出其他地址，则返回 `409 confirmed_email_required`，且什么都不改变，因此每次保存都把 `emailConfirmed: true` 原样发回的表单不会确认一个没人看过的地址。`POST /api/v1/profile/confirm-email` 用验证邮件中的令牌做同样的事。

如果提供方按地址识别用户，旧地址会作为一个登录身份留在账户上。在该地址交给别人之前，请[移除这个登录身份](admin-api#unlink-external-identity)（`DELETE /api/v1/profile/{userId}/identities/{provider}/{externalUserId}`），否则那个人的公司登录会打开这个账户。

**[重新发送邀请](admin-api#resend-invite)**，让账户从头开始：账户原有的内容会被移除，链接发到新地址。如果密码重置[无法让人进入](#how-the-person-gets-back-in)，则以 `409 address_confirmation_required` 拒绝，且不移除任何内容：该链接会设置一个在任何地方都无法登录的密码。请改为确认地址。

**合并第二个账户**，当公司登录为同一个人又创建了一个账户时：[将标识符关联](admin-api#link-external-identity)到第一个账户（`POST /api/v1/profile/{userId}/identities`，使用第二个账户在 `externalLogins` 中列出的 `provider` 和 `providerKey`），如果第一个账户的地址仍在等待确认，请确认它。之后公司登录会打开第一个账户，第二个账户可以[删除](admin-api#delete-user)。

管理员设置的密码不能证明地址。用户点击管理员通过 [`send-verification-email`](admin-api#send-verification-email) 发出的链接也不能，该接口只向未确认的地址发信。

### 在公司迁移到新域名之前 {#before-a-company-moves-to-a-new-domain}

先在他们的连接上设置新域名。如果连接有 `AllowedDomains`，把新域名加进去；对于组织，还要[验证它](organizations#domain-verification)。然后再在目录中修改地址。带有 `AllowedDomains` 但其中没有新域名的连接，会拒绝该域名下的所有人。

### 换了人就要新建条目 {#a-new-person-needs-a-new-entry}

当账户要交给另一个人时，不要重命名目录条目。请为新的人添加一个新条目，并删除旧条目。重命名后的条目可能保留提供方用于登录的标识符（OIDC 的 `sub`，或 SAML 的 persistent NameID）。这样它会被当作同一个人的新名字：新的人第一次用公司登录时就会打开账户，而前一个人的密码、通行密钥和第二因素仍在账户上。

### 存储了什么 {#what-is-stored}

在地址未得到证明期间，账户带有自定义属性 `authagonal:server_record_no_registration_can_write:address_moved_not_proven`。使用自有 `IUserStore` 的主机必须持久化 `CustomAttributes`。如果账户的其他自定义属性没有给它留下空间，地址变更会以 SCIM `400 invalidValue` 拒绝，且不写入任何内容。将用户设为停用的请求不会因此被拒绝：地址保持不变，其余部分照常应用。对于原本已停用且保持停用的用户，客户端范围令牌的请求也以同样方式应用。

## 已知限制 {#known-limitations}

- **组的大小：**一个组最多包含 `Auth:MaxScimGroupMembers` 个成员（默认 10,000），存储提供程序也有自己的限制，因为一个组作为单个项存储：Azure Table Storage 上为 1 MiB，可容纳默认的 10,000 个；DynamoDB 上为 400 KB，使用 36 个字符的 ID 时约 10,500 个成员。提供程序无法容纳的组会以 `400` `invalidValue` 拒绝，并保持原样。
- **没有批量操作：**用户和组必须逐个预配。
- **没有排序：**在游标分页下，用户列表按存储顺序返回；组列表按创建日期排序。
- **没有密码管理：**通过 SCIM 预配的用户只能通过 SSO 进行身份验证。
- **写入墓碑而不是抹除：**`DELETE` 会停用资源并为其写入墓碑（根据 RFC 7644 §3.6，之后的 `GET` 返回 404），而不是永久删除本地用户记录。如需抹除，请使用管理 API。
- **客户端 ID：**不要让客户端 ID 以 `organization:` 开头。组织的组就存储在该前缀之下。
- **并发创建：**同一时刻的两个 `POST` 可能让一个组织的两个成员得到同一个 `externalId`。
- **创建期间被占用的 `externalId`：**向 `/scim/v2/Users` 发送 `POST` 时，如果其 `externalId` 在写入过程中被另一个账户占用，会返回 `500`，新建的账户没有 `externalId` 索引，也未预配到应用。重复发送该 `POST` 会因其 `userName` 返回 `409`。
- **两次被拒绝的更改：**`PUT` 或 `PATCH` 的 `externalId` 被另一个账户抢占，而自己的账户又无法恢复原状（因为其间账户又被写入，或者原来的地址已被占用）时，会返回 `500`，更改仍然生效，账户上的 `externalId` 也包括在内，而索引仍指向另一个账户。写入之后的步骤都不会执行：如果该更改停用了账户，其授权会保留到请求被再次发送为止，再次发送会返回 `200`、撤销授权并运行 `IAuthHook`。索引仍指向另一个账户。
