---
layout: default
title: 组织
locale: zh-Hans
nav_order: 14
---

# 组织

组织是你租户内的一个客户。一个部署可以服务许多组织：每个组织都有自己的身份、自己的成员，以及在你的应用所收到的令牌上属于它自己的 `org_id`。

## 概述 {#overview}

在引入组织之前，用户记录携带一个 `OrganizationId` 字符串（由 TCC 预配或 SCIM 令牌绑定写入），该字符串以 `org_id` 声明的形式发出。但没有任何地方能说明这个组织*是什么*、谁属于它，或者它到底能否被用作身份验证的目标。

`Organization` 为其提供了一条记录：一个不可变的不透明 ID、一个不可变且在租户内唯一的 slug、一个显示名称、一个启用标志、一个元数据集合，以及一个品牌覆盖。`OrganizationMembership` 记录了谁属于该组织，它才是真正授权为该组织签发令牌的依据。

**它的用途。**一个按客户部署产品的 ISV（每个客户一个应用实例、一个数据库，按主机名解析）注册一个租户，并为每个客户注册一个组织。它的应用从访问令牌上读取 `org_id`，并拒绝任何不属于它所服务实例的请求。应用过去自己做出的路由决策，现在由授权服务器做出，并由一个签名声明加以证明。

**租户仍然是隔离边界。**一个签名密钥、一个签发者、一个用户存储。组织在该边界*之内*对身份进行划分；它不会创建第二个边界。同一租户中的两个组织共享一个用户目录，一个用户可以属于多个组织。

**尚不支持：**

- **没有组织选择器。**属于多个组织的用户，在未指定任何组织的请求上会得到 `account_selection_required`，依赖方可以据此带上参数重试。没有让用户进行选择的托管界面。
- **没有委派的组织管理。**没有任何权限能让客户自己的管理员管理其成员。

## 创建组织 {#creating-an-organization}

组织通过 `IOrganizationStore` 存储。在创建任何组织之前，必须先有一个持久化实现。内置的默认实现是空的且只读的，会拒绝写入，并在消息中指出缺失的注册。这是有意为之：组织记录决定令牌的签发，而进程本地的字典会让每个尚未得知撤销的节点继续签发令牌。

自定义组织存储必须持久化 `Organization.SignInRules`、`Organization.Scim` 和 `Organization.DomainsCheckedAt`，以及每个域名上的 `LastConfirmedAt`, `FirstMissedAt`, `LastMissedAt`, `MissedChecks`, `LapsedAt`。自定义成员关系存储必须持久化成员关系的 `GroupRoles`、`NeverAdmitted` 及其完整的 `Scim` 关联，其中包括 `TurnedOff` 和 `RefusedUserName`。自定义 SCIM 令牌存储必须持久化 `ScimToken.OrganizationScoped`：读回时缺少它的组织范围令牌会以 `401` 被拒绝。自定义 SCIM 组存储必须在每次写入时设置新的 `ScimGroup.WriteId`，并持久化它和 `ScimGroup.Unconfirmed`。

```csharp
await organizationStore.UpsertAsync(new Organization
{
    Id = "org_7f3a",              // opaque, immutable, emitted as org_id
    Slug = "international-sos",   // tenant-unique, immutable, emitted as org_slug
    DisplayName = "International SOS",
    CreatedAt = DateTimeOffset.UtcNow,
});
```

`Slug` 必须匹配 `^[a-z0-9](?:[a-z0-9-]{0,62}[a-z0-9])?$`：1 到 64 个字符，由小写字母、数字和位于中间的连字符组成，不能以连字符开头或结尾。之所以要求小写，是因为 `organization` 参数在查找 slug 之前会被转换为小写，所以大写的 slug 将是任何请求都无法解析到的值。

`Slug` 在租户内必须唯一，并且 **ID 和 slug 共享同一个命名空间**：如果 upsert 的 slug 已被另一个组织占用，存储会拒绝它；同样，如果其 slug 等于另一个组织的 ID，或其 ID 等于另一个组织的 slug，也会被拒绝。两条记录对应同一个值，会使 `organization` 参数指向一个组织，而每个已存储的 ID 却指向另一个组织。

`Id` 必须匹配 `^[A-Za-z0-9._~-]{1,200}$`：与 `organization` 参数的形式相同，因此每个 ID 都始终可以作为该参数发送。不符合此形式的 ID 是任何请求都无法选中的 ID，而被限制到这种 ID 的客户端会拒绝每一个请求。

`Id` 还**应当**至少包含一个 slug 中不允许出现的字符：大写字母、`.`、`_` 或 `~`。ID 和 slug 共享同一个查找命名空间，而全小写的值会优先按 slug 解析，因此本身形似 slug 的 ID，之后可能会因为有人占用了这个 slug 而在创建时被拒绝；而带有非 slug 字符的 ID 则永远不会。新 ID 的推荐形式是带 `org_` 前缀的不透明值（`org_7f3a9c`）：`_` 在 slug 中不合法，因此仅凭这个前缀就能保证这一点。系统不强制任何约定，而该字段中已有的值是任意的：它们来自下游应用的 TCC `/try` 响应（`TccProvisioningOrchestrator`），或运维人员的 SCIM 令牌绑定（`ScimToken.OrganizationId`，由 `ScimUserEndpoints` 标记在新用户上）。

`Id` 和 `Slug` 在实践中都是不可变的。依赖方会将它们与自己所服务的实例进行比较，并会把它们硬编码，因此修改其中任何一个都会造成没有任何错误消息的服务中断。`DisplayName` 可以自由修改，它是界面上显示的内容。

## 授予成员资格 {#granting-membership}

```csharp
await membershipStore.UpsertAsync(new OrganizationMembership
{
    OrganizationId = "org_7f3a",
    UserId = user.Id,
    Status = MembershipStatus.Active,
    JoinedAt = DateTimeOffset.UtcNow,
    CreatedAt = DateTimeOffset.UtcNow,
});
```

`Status` 为 `invited`、`active` 或 `suspended`。**只有 `active` 才授权签发令牌。**账户自身的 `OrganizationId` 并非来自成员资格，`invited` 成员资格不会从中拿走任何东西：受邀且账户已指向该组织的人仍会获得 `org_id`（见下文规则 5）。采用暂停而不是删除，可以保留谁邀请了谁的记录。第四个值 `removed` 只由组织目录的 [SCIM `DELETE`](scim#accounts-and-active) 写入，用于仅删除该行并不能把此人拒之门外的情况。它不是成员资格：成员 API 和 SCIM 都不显示它，通过任一方式添加此人时会用一个新行覆盖它。自行读取 `IOrganizationMembershipStore` 的宿主会看到这些行，必须跳过它们。管理员通过成员 API 对 `removed` 行执行 `DELETE` 会返回 `204`，并解除目录的阻止：如果开启了自动成员资格，符合条件的人在下一次获取令牌时重新成为成员。没有任何路由会列出这些行。

### 邀请 {#invitations}

`invited` 行带有 `InvitedByUserId`、`InvitedAt` 以及提供给受邀者的角色。管理 API 在邀请某人加入组织时会写入这样一行([邀请用户](#inviting-people)),主机也可以自行写入。库在以下三种情况下把该行提升为 `active`(保留角色、邀请人和邀请时间,并设置 `JoinedAt`):

- **接受邀请时。** 通过邀请链接设置密码会确认邮箱地址,库的激活钩子会把该用户所有 `invited` 成员关系改为 `active`,并写入 `organization.member.joined`。
- **通过组织范围的 SAML 或 OIDC 连接登录。**由该组织自己的 IdP 为此人担保，即视为接受邀请（`FederatedOrganizationBinding`，0.30.2）。否则，一个只通过 SSO 登录的被邀请者会被成员资格检查拒绝签发令牌。
- **自动成员资格**（见下文），当用户符合条件时。只有在本人自己登录时，它才记录 `JoinedAt`。

只有当某人没有任何组织的**未接受邀请**时，[目录](scim#changing-people)才会移动其地址。邀请从发出起到本人接受之前都是未接受的，下列情况会结束它：

- 本人点击邮件中的链接（邮箱确认、密码重置或邀请）：账户的所有未接受邀请；
- 通过组织自己的 SAML 或 OIDC 连接登录：该组织的邀请；
- 本人自己的一次登录中，[自动成员资格](#verified-domains-and-automatic-membership)将其加入，或发现其已是有效成员：该组织的邀请；
- 管理员以 `active` 添加该成员，或将其设为 `active`：该组织的邀请。

目录的任何操作（创建、`active: true`、`PUT`、`PATCH`）都不会结束邀请，移除成员（由目录或管理员）或再次添加也不会。在邀请未接受期间，成员资格为 `invited`，或有 `InvitedAt` 而没有 `JoinedAt`。管理员把已接受的成员改回 `invited` 会产生一个新的未接受邀请。此时 `JoinedAt` 会被清空。更改成员资格并不记录任何关于地址的信息,因此重新发送邀请是否保留其密码、认证因素和外部登录,取决于为其地址记录的接受情况(见下文)。当带有未接受邀请的成员资格消失时，账户会在属性 `authagonal:server_record_no_registration_can_write:never_accepted:{organizationId}` 中记录。删除组织同样让它的邀请保持未接受状态,只有一个例外,适用于删除组织时仍然存在的成员资格行:如果账户为其当前地址记录过接受,或某个组织的目录创建了此账户且仍与之关联,则不写入记录,移除该组织此前的记录,该邀请也不再处于未接受状态。如果已经没有这样的行，先前移除时留下的记录会保留。有些账户已经在使用中：为其当前地址记录过接受的账户、登录过的账户（记录过登录或关联了外部登录），或由某个组织的目录创建且仍与之关联的账户。对这样的账户，关于某个此后已被删除的组织的记录不再算作未接受的邀请，因此不会阻止目录移动地址。对其他任何账户，它仍然算数。如果账户已没有空间写入该记录，且没有保留已移除的成员资格，该记录会随成员资格一并丢失。一个账户最多记录 20 个组织：如果已记录了另外 20 个组织的未接受邀请，则会丢弃记录时间最早的一条，为新记录腾出位置。

`suspended` 行和 `removed` 行在所有这些情况下都保持原状态：接受邀请只会在其上记录 `JoinedAt`，不做其他改动。

### 已验证域名与自动成员资格 {#verified-domains-and-automatic-membership}

`Organization.Domains` 保存组织已申领的邮箱域名,每一项是 `OrganizationDomain { Domain, VerificationToken, CreatedAt, VerifiedAt }`，另有[复查](#re-checking-a-verified-domain)维护的值（`LastConfirmedAt`, `FirstMissedAt`, `LastMissedAt`, `MissedChecks`, `LapsedAt`）。复查最近一次查询健康申领的时间是整个组织的一个日期 `Organization.DomainsCheckedAt`。`Domain` 以小写存储,不含空格和末尾的点。管理 API 存储被申领的域名,通过携带 `VerificationToken` 的 DNS TXT 记录证明控制权,并设置 `VerifiedAt`([域名验证](#domain-verification));该记录需要一直保持发布，因为它会被[复查](#re-checking-a-verified-domain)。拥有自己验证流程的主机可以用 `"verified": true` 将域名记为已验证，这会在不做 DNS 检查的情况下设置 `VerifiedAt`，并且不保留 `VerificationToken`，因此不会去查找记录；自行设置 `VerifiedAt` 的主机出于同样的原因让 `VerificationToken` 保持为空。

`Organization.AllowAutoMembership`（默认关闭）允许用户无需邀请即可加入。当组织被**显式**选中（携带而来的刷新授权、`organization` 参数、组织范围的连接，或恰好被限制到该组织的客户端），且用户没有活跃的成员资格时，如果以下条件**全部**成立，用户就会成为成员：

- 组织已启用，且 `AllowAutoMembership` 已开启，
- `AuthUser.EmailConfirmed` 为 true，
- 邮箱中最后一个 `@` 之后的部分，转换为小写后，与某个设置了 `VerifiedAt` 且未设置 `LapsedAt` 的域名**完全**相等。已验证的 `acme.com` 不会接纳 `user@eu.acme.com`。

无论地址是以何种方式、在何时确认的，`EmailConfirmed` 都算数：此前已确认的账户符合条件，包括在组织验证该域名之前通过另一个连接登录而得到确认的账户。

缺失的行会被创建为不带角色的 `active`；`invited` 行会被提升；`suspended` 行和 `removed` 行永远不会被触及。这一规则在授权时以及每次刷新时都会应用，因此在该标志开启期间，删除一个符合条件的成员的行并不能把他们拒之门外（他们会在下一次获取令牌时重新加入）；请改为暂停他们。仅从 `AuthUser.OrganizationId` 继承而来的组织永远不会自动加入。每次自动加入都会以 Information 级别记录日志。

在本人自己的登录（授权请求，或本人批准的设备）时，即使该行已经是 `active`，这也视为接受了对该组织的[邀请](#invitations)。刷新和管理员请求的令牌不代表任何人登录：`invited` 行仍会被提升，但没有 `JoinedAt`，邀请保持未接受，直到本人登录。

### 来自 SCIM 令牌的成员资格 {#membership-from-a-scim-token}

使用 `organizationId` 签发的 SCIM 令牌会把该值作为 `org_id` 标记在它创建的每个用户上。与 SSO 连接一样,`POST /api/v1/scim/tokens` 会以 `400 unknown_organization` 拒绝不指向任何组织的 `organizationId`(格式错误的则返回 `400 invalid_request`),因此通过管理 API 签发的令牌绝不会带有没有任何组织列出的标签。当该 id 指向某个组织时,创建时还会写入一条无角色的 `active` 成员关系,并记录审计 `scim.organization_member_added`。已经带有不指向任何组织的 id 的令牌仍然只是一个标签。仅在创建时生效:之后的同步不会重新打标签或添加成员。参见 [SCIM](scim#tagging-a-connectors-users-with-an-organization)。

这样的令牌并不限定于该组织。[组织范围](scim#organization-scoped-scim)的凭据则限定于该组织，并预配其成员和组。

### 列出与删除 {#listing-and-deleting}

`IOrganizationStore.ListPageAsync(cursor, limit)` 和 `IOrganizationMembershipStore.ListByOrganizationPageAsync(organizationId, cursor, limit)` 返回一页结果（`Items` 和一个不透明的 `NextCursor`，最后一页时为 null）。`limit` 会被限制在 1..200 之间，格式错误的游标会抛出 `ArgumentException`。游标基于键集，因此在两次读取之间添加或删除的行永远不会导致页面错位或重复。两者都有基于不分页列表的默认实现，因此自定义存储仍能编译通过；Azure Table 存储则以服务器端范围查询重写了它们。

通过管理端的 `DELETE /api/v1/profile/{userId}`、客户端范围令牌的 SCIM `DELETE /scim/v2/Users/{id}` 或 SCIM 回收路径删除用户时，也会删除该用户持有的每一条成员资格（使用带 `IOrganizationMembershipStore` 的 `AccountArtefactPurge.PurgeAsync`；三存储参数的重载不会清除任何成员资格）。拥有自己删除路径的宿主也必须传入成员资格存储，否则组织会继续列出已删除的成员。

## 通过 HTTP 管理组织 {#administering-over-http}

管理 API(`AdminApi:Enabled`,管理范围)负责管理组织、成员关系、域名和邀请。[管理 API](admin-api#organizations) 页面给出了每个请求、每个成功状态和每个错误码;概览如下:

| 路由 | 用途 |
|---|---|
| `GET /api/v1/organizations`、`POST /api/v1/organizations` | 列出(分页)与创建 |
| `GET /api/v1/organizations/{idOrSlug}`、`PUT /api/v1/organizations/{id}`、`DELETE /api/v1/organizations/{id}` | 读取、更新、删除(成员、组织的 SCIM 组及其组织范围的 SCIM 令牌随之删除) |
| `GET /api/v1/organizations/{id}/members`、`POST /api/v1/organizations/{id}/members`、`PUT /api/v1/organizations/{id}/members/{userId}`、`DELETE /api/v1/organizations/{id}/members/{userId}` | 列出、添加、更改状态和角色、移除 |
| `POST /api/v1/organizations/{id}/domains`、`POST /api/v1/organizations/{id}/domains/{domain}/verify`、`DELETE /api/v1/organizations/{id}/domains/{domain}` | 申领、证明并释放一个邮箱域名 |
| `GET /api/v1/organizations/{id}/events` | 组织已记录的[事件](#organization-events)，最新的在前（未启用事件时为 404） |
| `GET /api/v1/organizations/{id}/scim`、`PUT /api/v1/organizations/{id}/scim`、`DELETE /api/v1/organizations/{id}/scim` | 读取、设置和清除组织的 [SCIM 设置](admin-api#scim-settings) |
| `GET /api/v1/organizations/{id}/sign-in-rules`, `PUT /api/v1/organizations/{id}/sign-in-rules`, `DELETE /api/v1/organizations/{id}/sign-in-rules` | 读取、设置和清除组织的登录规则 |
| `POST /api/v1/organizations/backfill` | 把旧的 `OrganizationId` 值转换为组织 |
| `GET /api/v1/profile/{userId}/organizations` | 某个用户所属的组织 |
| `POST /api/v1/profile/invite`、`POST /api/v1/profile/{userId}/resend-invite` | 通过邮件邀请某人、重新发送邀请 |

使用本库的 SQL、DynamoDB 和 Azure Table 存储时，与组织删除重叠的更新返回 `404 organization_not_found`，不会把组织写回。

在有人正被加入时删除的组织不会保留任何人。成员 API、邀请、SCIM 创建、自动成员资格、组织自己的 SSO 连接以及回填，都会在写入行之后重新读取组织，若组织已不存在则撤回该行。此时成员 API 和邀请返回 `404 organization_not_found`，邀请会移除它创建的账户。组织的目录得到 `404`。如果自动成员资格正在让某人加入，该请求的响应与组织不存在时相同。客户端范围令牌的 SCIM 创建仍会创建账户，但不带组织。回填不计入该成员资格。通过组织自己的连接的登录会完成，但会话仍绑定在该组织上：授权以 `access_denied` 拒绝它，与任何连接所属组织已不存在的会话一样。对仍指向此前已删除组织的连接同样如此，它也不会留下任何成员资格。

失败时返回 `{ "error": "<code>", "error_description": "..." }`,状态为 `400`(输入无效)、`404`(未找到)、`409`(冲突)或 `502`(`invite_email_failed`)。一个组织连同域名、元数据和品牌设置是作为单个条目存储的,因此超出存储提供程序能容纳大小的组织(在 Azure Tables 上,单个属性 64 KiB 或总计 1 MiB;在 DynamoDB 上为 400 KB)会得到 `400 organization_too_large`。

## 域名验证 {#domain-verification}

`POST /api/v1/organizations/{id}/domains`,请求体为 `{ "domain": "acme.com" }`,会申领该域名(未验证),并返回 `201` 以及需要发布的记录:`recordName`(`_authagonal-org.acme.com`)和 `recordValue`(`authagonal-org-verify=<token>`)。令牌是 256 位随机数,每次申领一个。请在该名称下发布一条值完全相同的 TXT 记录,然后调用 `POST /api/v1/organizations/{id}/domains/acme.com/verify`。

匹配时会设置 `VerifiedAt` 并写入 `organization.domain_verified`。失败是 `409 verification_failed`,绝不会是带 `verified: false` 的 `200`,其描述会写明需要发布的记录名称和值,以及实际找到的内容。验证已验证的域名会原样返回，已失效的域名除外：此时会重新查询记录，匹配则解除失效并写入 `organization.domain_recovered`。一个域名最多只属于一个组织,无论是否已验证(`domain_taken`)。移除域名会停止今后的自动加入,不会移除任何人。

DNS 读取通过 `ITxtResolver`(`Authagonal.Core.Services`)进行:`ResolveTxtAsync(name, ct)` 返回在某个名称下发布的 TXT 值,当该名称的服务器答复没有记录时返回空列表,查询失败时抛出异常(报告为 `verification_failed`;异常文本绝不会返回)。默认实现通过 DnsClient 读取真实 DNS,并把一条记录的各个字符串拼接成一个值。它以 `TryAdd` 注册,因此你在 `AddAuthagonal()` 之前注册的解析器(内部解析器、DNS over HTTPS)优先生效。你自己的解析器不得缓存:每次调用都必须查询 DNS,否则已删除的记录会一直被找到。

### 已验证域名的复查 {#re-checking-a-verified-domain}

域名可能易主，因此一次证明并非永久有效。服务器大约每天重新查询一次每个已验证域名的记录。既未缺失也未失效的域名称为健康域名。一个组织中没有自己的 `lastConfirmedAt`（见下文）的健康域名一起查询：其中任何一个到期时，它们都在同一次运行中查询。带有自己日期的健康域名按该日期到期，并且不会使其他域名到期。缺失或已失效的域名按自己最后一次缺失的时间到期。一次查询有三种结果：

- **找到**：记录存在且带有该申领的令牌。没有自己日期的健康域名不会被写入任何内容：组织的查询全部完成后，一次写入把组织的 `DomainsCheckedAt` 设为这些查询开始的时间，因此一天的健康检查对该组织只是一次写入，无论它有多少个域名。检查未能完成的健康域名（未计数的查询失败，或存储出错）不会阻止这次写入：这次写入给它一个自己的 `LastConfirmedAt`，即它此前显示的日期，之后按该日期到期时单独重新查询，通常就是下一次运行。如果组织的行没有空间记录这些日期，`DomainsCheckedAt` 会不带它们写入，这样的域名随后显示为在该次运行时已确认。如果一个组织有超过十个检查未能完成，说明解析器或存储出了故障：不写入任何内容，下一次运行重新查询全部域名。一条记录都没有找到时同样不写入任何内容，只有一种例外：所有检查都已完成，且有缺失因组织的行没有空间而无法记录时，仍会写入 `DomainsCheckedAt`，这样其中没有自己的 `lastConfirmedAt` 的域名就不会在每次扫描时被重新查询。如果每个健康域名都带有自己的日期，则不进行这次写入。曾经缺失或失效的域名会清除缺失记录并得到一个 `LastConfirmedAt`，在此后某次找到其记录的运行写入 `DomainsCheckedAt` 时该值被移除。如果组织中还有没有自己日期的健康域名，而某次运行只查询了带有自己日期的域名，则 `DomainsCheckedAt` 保持不变，日期记在找到的域名上。
- **缺失**：DNS 答复该名称不存在、没有 TXT 记录，或没有任何一条记录包含该令牌。失败的查询也可能计为缺失（见下文）。第一次缺失时设置 `FirstMissedAt`，同时把最后一次找到记录的时间作为 `LastConfirmedAt` 保存在申领上（如果组织记录还有空间），`MissedChecks` 记录次数。当记录在整个宽限期（默认 7 天）内一直缺失，并且至少有三次检查未找到它时，域名**失效**（`LapsedAt`）。宽限期从 `FirstMissedAt` 起计算，到之后某次同样未找到记录的检查为止，且只跨越间隔不超过宽限期（如果 `IntervalHours` 的两倍更长，则以它为准）的各次检查：如果上一次未找到距今超过这个时长，`FirstMissedAt` 和 `MissedChecks` 会重新开始。因此，当某个域名两次检查的间隔超过这两者时（因为相对于域名数量，每次运行处理得太少），任何域名都不会失效：请调大 `Organizations:DomainRecheck:MaxLookupsPerRun` 或宽限期。在扫描间隔保持默认、每次运行的查询次数足够时，记录一直缺失的域名会在第一次缺失后的宽限期再加大约两个检查间隔（每次检查再加一个扫描间隔）之内失效；无论宽限期多短，都需要三次检查未找到记录。当 `GraceDays` 为 `0` 时，无论间隔多久，三次未找到都会使域名失效。
- **查询失败**：超时、`SERVFAIL`、`REFUSED`、没有解析器、转介（referral），或任何对该名称没有给出结论的情况。这时服务器会查询一个对照名称 `Organizations:DomainRecheck:ControlName`（默认 `example.com`），任何申领者都无法控制它。如果对照名称得到答复，说明服务器的 DNS 正常，只有该域名的名称查询失败：本次检查计为缺失，宽限期和审计记录与缺失相同。如果对照查询也失败，则不做任何改变，该域名仍处于到期状态，之后的运行会再次检查它。这没有时间限制：只要对照名称得不到答复，失败的查询就永远不会被计数，任何域名都不会因此失效，无论持续多久；每次运行都会为每个这样的域名记录一条警告。因此，无法发出 DNS 查询的服务器永远不会让域名失效，域名的持有者也无法通过破坏查询来让旧的证明继续有效。最后这一点只在解析器迟早会停止提供过期记录时成立：如果解析器配置为无限期提供过期记录，查询被破坏后它仍会用旧记录作答，该记录即视为已找到。

域名失效后，不再有人仅凭邮箱地址自动加入，组织的目录也不会添加任何 `userName` 属于该域名或其子域名的新人（单独验证过的子域名按它自己的申领判断）。`POST` 不对 `emails` 地址应用这条规则：如果它创建的账户使用已失效域名下的地址，或组织已验证域名之外的地址，除非某个预配应用回应 `emailVerified`，否则该地址保持未确认。而针对尚不是活动或已停用成员的用户的 `active: true` `PUT` 或 `PATCH`，则会对账户当前的地址也应用这条规则（见 [SCIM](scim#organization-scoped-scim)）。无论登录规则是否将它们固定到某个租户或托管域名，组织自己的 OIDC 和 SAML 连接都照常添加成员。组织原有的内容保持不变：组织仍持有该域名，因此其他组织无法申领；`VerifiedAt` 保留；失效本身不会从现有成员那里移除任何东西：其会话和成员资格保持不变（之后更改地址或登录时仍可能遇到的情况见下面两段）。重新发布记录后，下一次检查会解除失效；调用 `POST /api/v1/organizations/{id}/domains/{domain}/verify` 可立即解除。如果用户的 `userName` 属于该域名且该用户尚不是活动或已停用的成员，组织的 SCIM 令牌会拒绝通过 `POST` 或 `active: true` 添加；它也不会凭该域名下的地址把别处的账户纳入，也不会确认这样的地址。目录尚未指明的成员会与目录建立关联。该域名上的[登录规则](#sign-in-rules)仍然适用。

如果目录把某个成员改到已失效域名中的另一个地址（新的邮箱，或在旧 `userName` 就是邮箱时使用新的 `userName`），即使旧地址已经确认过，新地址也处于未确认状态，因为没有任何东西为它担保。与目录做出的任何[地址变更](scim#a-change-of-address)一样，在新地址得到证明之前，账户原有的任何东西都打不开它：密码登录返回 `403 address_changed`。账户已有的公司登录可以证明它，而地址仍保持未确认。当服务器要求使用已确认的地址登录时（默认如此），密码登录随后会返回 `403 email_not_confirmed`，直到该地址得到确认；发到该地址的密码重置链接即可完成确认。用账户原来没有的登录方式首次登录时，该账户会被视为从未确认过邮箱：其登录方式会[重新开始](self-service-sso#adopting-an-account-that-never-confirmed-its-email)。

组织自己的 SSO 连接不再凭已失效的域名接管[属于其他组织的账户](self-service-sso#an-account-that-belongs-to-another-organization)。因此，同时属于两个组织的成员如果 OIDC subject 或 SAML NameID 发生变化，在域名失效期间会被本组织的连接拒绝，在域名已验证时则可以登录。这也会影响组织自己的成员：同时属于另一个组织、且此前从未通过该连接登录过的活动成员，会以 `access_denied` 被拒绝。如果该域名上的[登录规则](#sign-in-rules)只允许该连接，密码登录和密码重置也会被拒绝，因此在重新找到记录或管理员关联该账户（[`POST /api/v1/profile/{userId}/identities`](admin-api)）之前，该成员无法登录。这样的成员如果被目录改了地址，用账户已有的登录方式也会被拒绝，直到地址以其他方式[得到证明](scim#a-change-of-address)。来自其目录、用于启用某个从未创建完成的人员的 `PUT` 或 `PATCH`，会像创建一样以 `400 invalidValue` 拒绝。

**已知限制。** 在 DynamoDB 和 Azure Table 存储中，一个组织是一个有大小上限的单一项。如果存储的组织已接近该上限、连缺失的最小形式（见下文）也放不下，则不会记录任何缺失，域名也不会失效：每次查询此类域名的运行都会记录一条空间不足的警告。缩小该组织后，之后的运行即可记录。

记录发布期间，令牌是公开的，这是任何 DNS 证明都有的局限。域名的后任持有者如果记下了它，可以再次发布：记录随即被找到，失效也会随之解除。从组织中删除该域名会彻底终结这一申领，因为重新申领会生成新的令牌。递归解析器也可能在记录的 TTL 到期之前一直用缓存作答，因此已删除的记录在这段时间内仍可能被找到。配置为提供过期记录的解析器在 TTL 之后也会继续作答；如果对此不设上限，旧记录可能永远都能被找到：服务器所用的解析器必须设置上限。

第一次缺失和失效都会以警告级别记录日志并写入审计（`organization.domain_missed`、`organization.domain_lapsed`），重新找到记录时写入 `organization.domain_recovered`。管理 API 返回该域名的 `lastConfirmedAt`, `firstMissedAt`, `lastMissedAt`, `missedChecks`, `lapsedAt`，以及组织的 `domainsCheckedAt`。`lastConfirmedAt` 是最后一次找到记录的时间。申领自己带有日期时，以该日期为准，无论 `domainsCheckedAt` 是什么；没有自己日期的健康域名显示组织的 `domainsCheckedAt`，如果它的 `verifiedAt` 更晚，则显示 `verifiedAt`。管理员以 `"verified": true` 创建的申领没有验证令牌，从不被查询，显示 `null`。失效域名的 `verified` 仍为 `true`。每次未能完成的检查都会以警告级别记录日志，并附上该域名的组织和上次确认时间。找到记录不占用组织记录的空间，但记下一次缺失需要空间。放不下的缺失或失效会以最小形式再尝试写入一次：缺失不带 `lastConfirmedAt`；失效只写 `lapsedAt` 和 `lastMissedAt`，不带 `firstMissedAt`、`missedChecks` 和 `lastConfirmedAt`。这种失效占用的空间比此前记下的缺失更小，因此缺失已记下的域名有空间失效。如果连缺失的最小形式也放不下，就不会记下，在腾出空间之前该域名不会失效。申领带有自己日期时，它的 `lastConfirmedAt` 停在该日期；没有自己日期时，尽管记录没有找到，它仍显示为在组织的 `domainsCheckedAt` 时得到确认。每次运行会对无法记下缺失的域名发出警告，每个组织最多点名十个，其余给出数量。如果连 `DomainsCheckedAt` 的空间都没有，会有警告说明，并且每次运行都重新查询这些域名。请删除不再需要的域名。管理员的编辑会按读取时的内容保存组织，因此在记录某次检查或 `verify` 的过程中进行的编辑，可能撤销刚刚记录的内容：检查的结果会由下一次检查重新记录。如果第一次 `verify` 被某次编辑撤销，申领会保持未验证状态，而任何检查都不会查看未验证的申领：请再次调用 `verify`。

只有同时具有 `VerifiedAt` 和 `VerificationToken` 的申领才会被复查。如果主机在带有令牌的申领上自行设置了 `VerifiedAt`，它会像其他申领一样被复查：请清除令牌，或关闭复查。在 SQL、DynamoDB 和 Azure Table 存储中，无法读取的组织行会被跳过并记录日志，在修复之前不会复查其域名。

**升级之后。** 复查默认开启。由早期版本验证的申领视为最后一次确认于其 `VerifiedAt`，因此首次启动后不久就会被查询。如果它的 TXT 记录此后已被删除，大约一周后该域名将不再自动接纳新成员。要恢复，请重新发布记录（管理 API 会给出该域名的 `recordName` 和 `recordValue`）。要关闭复查，请将 `Organizations:DomainRecheck:Enabled` 设为 `false`；已经失效的域名会保持失效，直到重新验证。其他设置见[配置](configuration#verified-domain-re-check)。

**由谁运行。** `AddAuthagonal` 以托管服务的形式在集群领导者上运行复查。基于 `AddAuthagonalCore` 构建的主机（例如多租户主机）没有这项服务：请在一个节点上、在每个租户的作用域内调用 `OrganizationOperations.RevalidateDomainsAsync(options, cursor, ct)`，并在下一次调用时传回该租户的 `NextCursor`。

如果服务器的解析器对它只是不提供解析的名称答复“不存在”（分割视图 DNS 或过滤 DNS），这会计为缺失：请注册你自己的 `ITxtResolver`，或关闭复查。对照名称必须满足：只要服务器无法访问已申领域名所在的 DNS，对它的查询就会失败。只有当服务器的解析器能够答复已申领的域名、却不能答复 `example.com` 时，才应更改 `Organizations:DomainRecheck:ControlName`。仅由内部解析器提供解析的名称，在所有公共域名查询都失败时仍会得到答复，这些域名就会失效。

滚动升级期间，旧节点保存组织时会丢弃新字段。此时宽限期重新开始，已失效的域名会接纳成员，直到再次失效。旧节点不理会失效状态。

**无需 DNS 证明即视为已验证。** 已经自行掌握某个域名证明的主机,或从其他系统带入已验证域名的主机,可以跳过 TXT 记录:带有 `{ "domain": "acme.com", "verified": true }` 的 `POST /api/v1/organizations/{id}/domains` 会立即将申领记为已验证,无论是新的申领还是已有的未验证申领,并设置 `VerifiedAt`。其他组织的域名仍是 `409 domain_taken`,没有该标志时申领保持未验证。审计行为 `organization.domain_added`(新申领)或 `organization.domain_verified`(已有申领),其详情以 `proof=none` 结尾。这类申领不保留验证令牌，因此没有需要发布的记录，复查也不会处理它。已经验证过的申领保留其令牌并继续接受复查，`"verified": true` 不会解除失效。没有令牌的申领，其 `recordValue` 为空字符串；对这样一个未验证或已失效的申领调用 `verify`，会先为其分配令牌，并返回 `409 verification_failed` 以及需要发布的记录。

### 已验证域名对单点登录意味着什么 {#what-a-verified-domain-means-for-single-sign-on}

已验证的域名由其所属组织持有。属于**其他**组织的 SSO 连接不能接管该域名下的账户，也不能创建账户。在 `AllowedDomains` 中列出该域名的租户级连接会接管现有账户，并创建已确认的账户。没有 `AllowedDomains` 的租户级连接不会接管该域名下的账户，并以邮箱未确认状态创建未知用户。除非目录做出的[地址变更](scim#a-change-of-address)尚未得到证明，否则已经关联到上游主体的账户不会被重新判定。完整规则见[组织已验证的域名](self-service-sso#domains-an-organization-has-verified)。

没有任何组织验证过的域名不受保护：只申领而不验证，并不会改变哪些连接可以代表该域名。即便如此，组织自己的连接也不会在该域名下接管[属于其他组织的账户](self-service-sso#an-account-that-belongs-to-another-organization)。

## 回填 {#backfill}

在有组织之前,`AuthUser.OrganizationId` 是自由文本。`POST /api/v1/organizations/backfill` 按该字符串的完全相同值对用户分组,为每个不同的值创建一个组织,并为每个用户创建一条 `active`(无角色)的成员关系。slug 是该值的小写形式,其他字符的每一段连续字符折叠为一个连字符(冲突时依次为 `-2`、`-3`),显示名称就是该值本身,组织还会带上元数据键 `legacyOrganizationId` 作为标记。请求体为 `{ "dryRun": true }`;**默认是试运行**,即使没有请求体也是如此,试运行不会写入任何内容。

重复运行是幂等的:已经为某个值标记过的组织会被复用,即使之后改过名,已有成员关系的用户计入 `usersSkipped`。响应包含 `dryRun`、`organizationsCreated`、`membershipsCreated`、`usersSkipped`、`organizations`(前 50 个,每个带有 `legacyValue`、`slug` 和 `users`)以及 `truncated`。一次运行最多扫描 50,000 个用户;`truncated: true` 表示需要再次运行。真正的运行会写入 `organization.backfill`。

## 邀请用户 {#inviting-people}

`POST /api/v1/profile/invite` 接受 `email`(必填)、`firstName`、`lastName`、`locale`、`organizationId` 和 `organizationRoles`。它会立即创建账户(未确认,没有可用的密码),并通过邮件发送一个链接;响应为 `200`,内容为 `{ "userId", "email" }`。提供 `organizationId` 时,它还会写入一条带有角色、`InvitedByUserId`(调用的管理员)和 `InvitedAt` 的 `invited` 成员关系,邮件会写明组织名称并采用该组织的品牌([品牌定制](branding#organisation-branding-in-invitation-emails))。与组织有关的所有检查都在账户存在之前完成,因此被拒绝的邀请不会留下孤立的用户。只能邀请新账户:已存在的地址返回 `409 user_already_exists`,已有的用户请通过 `POST /api/v1/organizations/{id}/members` 添加。

链接携带一个一次性的 `password_reset` 授权,有效期七天,由现有的 `POST /api/auth/reset-password` 兑换;没有第二个兑换端点。设置密码会确认邮箱地址并触发 `IAuthHook.OnEmailConfirmedAsync`,库自身的激活钩子会把该用户所有 `invited` 成员关系改为 `active`(保留角色、邀请人和邀请时间,并设置 `JoinedAt`),并以新成员为操作者写入 `organization.member.joined`。`suspended` 或 `active` 的行不会被触及,存储故障只会被记录日志,绝不会让确认失败,并且该钩子是幂等的。只要库触发 `OnEmailConfirmedAsync`,它就会运行,无论你的主机注册了哪些钩子。

`POST /api/v1/profile/{userId}/resend-invite` 生成新链接并发送:`404 user_not_found`;地址确认后为 `400 already_accepted`(请改用密码重置;重置邮件只发给有密码的账户);发送抛出异常时为 `502 invite_email_failed`。[地址被目录修改过](scim#a-change-of-address)的账户,在新地址得到证明之前既不算已确认,也不算已接受:链接会发出,账户原有的内容会先被移除。如果因为新地址的域名被路由到某个连接而无法用任何密码登录，则改为返回 `409 address_confirmation_required`，且不移除任何内容：请[确认该地址](scim#what-an-administrator-can-do)。任何尚未确认的账户，如果其地址域名上的某条[登录规则](#sign-in-rules)不包含密码，也会得到同样的响应，因为该链接用于设置密码，而在那里设置密码会被拒绝：不移除任何内容，也不发送任何邮件。首次邀请更宽容:发送失败只会记录日志,用户和链接仍然存在,因为邀请可以重新发送。当用户恰好有一条 `invited` 成员关系时,重新发送的邀请会写明组织名称。**向从未确认过的地址重新发送前请先检查:** 除非账户上为其当前地址记录过一次接受,否则重新发送会先移除其密码、外部登录、第二因素、会话和授权(已经发出的密码链接和邀请链接除外),用户需要通过新链接重新设置。接受是针对某一个地址记录的,保存的是该地址的摘要,只有当账户仍使用该地址时才算数:迁到其他地址的账户需要重新接受,迁回原地址时,只有在此期间没有为其他地址记录过任何内容,才会再次被认可,因为一个账户只保存一条这样的记录。以下情况会记录:打开了邮件中的确认链接或密码链接(接受邀请即打开其中一个);管理员确认了地址(`POST /api/v1/profile/confirm-email`,或向 `PUT /api/v1/profile` 发送 `emailConfirmed: true`);经受账户当前地址信任的连接登录(该登录声明的就是这个地址,提供方没有返回 `email_verified: false`,且该域名没有路由到其他连接);以及已确认的地址失去已确认状态时:`emailConfirmed: false`、目录改名,或导入、迁移。把某人加入组织或把成员关系设为有效与地址无关,什么也不记录。如果重新发送在运行期间发现已经有了这样的记录,或者地址已被确认,它会回答 `already_accepted`,并且不发送任何邮件。在重新发送最后一次写入账户之后才接受的人，会保留其接受时使用的内容，邮件仍会发出。已经开始的移除会执行完:通过邮件链接设置的密码会保留;而在密码被清除之后、外部登录被移除之前才记录下接受的登录,两者都不会保留,此时再次发送邀请会发出链接且不移除任何内容。此前的版本从未写过这条记录,因此来自旧版本且仍未确认的账户没有记录:重新发送会让账户从头开始,本人需从邮件中重新接受。其中包括:在 v0.32.0 上受邀、从未打开过邮件链接、仅通过所在组织的 OIDC 或 SAML 连接登录来接受的人(升级后的某次登录已按上文记录其地址的除外;如果连接不受该地址信任,或提供方声明的是另一个地址,登录不会记录任何内容);通过链接接受、之后被管理员将地址设为未确认的账户;以及导入的或由管理员创建且从未确认的账户(即使每天都在使用)。要让这类账户保留现有内容,请不要先重新发送:让管理员通过 `PUT /api/v1/profile` 的 `emailConfirmed: true` 将地址标记为已确认。如果地址是目录改过的,同一请求还必须在 `email` 中发送新地址。之后重新发送返回 `already_accepted`,且不移除任何内容。如果账户有密码,且该地址所在域名上没有[登录规则](#sign-in-rules)禁止使用密码,也可以改由用户使用密码重置,该链接会记录接受(在已变更地址尚未得到证明的账户上,重置会移除账户原有的内容);否则不会发送任何邮件。只要账户的地址仍是发送时的地址,已经发出的邀请链接就仍然可用。

邮件通过 `IEmailService.SendUserInviteEmailAsync(toEmail, tenantName, acceptUrl, locale, ct, organization)` 发送,这是一个带默认实现的接口成员,其主体发送带有接受链接的密码重置邮件,因此拥有自己 `IEmailService` 的主机仍能送出可用的链接;重写它即可发送你自己的邀请。内置发送器在库支持时用发出邀请的管理员的语言撰写邀请(它识别的第一个 `Accept-Language`,否则用请求的 `locale`),否则用受邀者的语言,再否则用英语。

`IInviteLinkBuilder`(`Authagonal.Core.Services`)决定链接指向哪里:`Task<string> BuildAcceptUrlAsync(string token, Organization? organization, CancellationToken ct = default)`。默认返回 `{issuer}/accept-invite?p=<token>`,对于加入组织的邀请会加上 `&organization=<slug>`,两者均经过转义。在 `AddAuthagonal()` 之前注册你自己的实现(以 `TryAdd` 添加),即可在别处提供该页面,例如组织自己的域名;邀请和重新发送都通过它构建所有链接。

## 接受邀请页面 {#the-accept-invite-page}

登录应用在主机根路径提供 `/accept-invite`,位于 `/login` 基础路径之外,独立服务器的 SPA 回退会提供它。页面从 `p` 读取令牌,要求输入两次新密码,按密码策略校验后提交到 `/api/auth/reset-password`。链接带有 `organization` 时,页面会显示该组织:如果主机的启动数据(`getOrganization()`)包含同一个组织,就显示其显示名称,否则显示链接中的 slug,独立服务器显示的就是 slug。没有令牌的链接会显示“无效或已过期”的消息,且不显示表单;令牌未知或已过期时,提交密码后会显示同样的消息。被服务器拒绝的密码(`weak_password`)会显示服务器返回的消息。文本提供全部十一种语言。基于 npm 包的主机从 `@authagonal/login` 导入 `AcceptInvite` 并将其挂载到 `/accept-invite`。

## 在代码中调用服务 {#calling-the-services-from-code}

端点很薄:`OrganizationOperations` 和 `UserInviteOperations`(`Authagonal.Server.Services`,以作用域方式和 `TryAdd` 注册)承载每一条规则、每一个错误码和每一行审计,因此主机自己的界面(门户路由、工具)可以调用它们并写入相同的行。`OrganizationOperations` 提供 `ListPageAsync`、`GetAsync`、`CreateAsync`、`UpdateAsync`、`DeleteAsync`、`ListMembersPageAsync`、`AddMemberAsync`、`UpdateMemberAsync`、`RemoveMemberAsync`、`AddDomainAsync`、`VerifyDomainAsync`、`RemoveDomainAsync`、`ListUserOrganizationsAsync` 和 `BackfillAsync`;`UserInviteOperations` 提供 `InviteAsync` 和 `ResendInviteAsync`。`OrganizationScimOperations` 提供 `GetSettingsAsync`、`SetSettingsAsync` 和 `ClearSettingsAsync`。它们以字符串形式接收审计操作者,不使用任何 HTTP 类型;谁可以调用它们(谁可以邀请加入组织、邀请可以多频繁地重新发送)由主机的策略决定。

每个方法都返回 `OperationResult<T>`:`Outcome`(`Ok`、`Invalid`、`NotFound`、`Conflict` 或 `Failed`)、`Value`、`Error`(错误码)、`Message`、`Fields` 和 `Succeeded`。管理 API 把结果映射为 `400`、`404`、`409` 和 `502`。列表返回 `ResultPage<T>`(`Items` 和 `NextCursor`)。`ListUserOrganizationsAsync` 和 `BackfillAsync` 直接返回其值。

## 登录规则 {#sign-in-rules}

组织可以规定其成员能用哪些登录方式进入。规则是 `Organization.SignInRules`;它通过 HTTP 设置([管理 API](admin-api#sign-in-rules)),并随组织一起存放在每种存储中。空值表示没有规则:主机提供的任何方式都允许,与该属性出现之前一样,之前写入的行读作空值。既不设置规则也不提供 `registrationDomains` 的主机,看不到任何响应发生变化。

```json
{
  "methods": ["password", "entra"],
  "tenantPins": { "entra": ["a-tenant-guid"] },
  "hostedDomainPins": ["google"]
}
```

- `methods` 列出允许的方式:`password`、`passkey`,或某个 OIDC 或 SAML 连接的 id,可以是租户级的,也可以是组织自己的。主机的 Microsoft、Google 和 Apple 登录都是 OIDC 连接,因此用主机给它们起的 id 来指称(上面的 `entra` 和 `google` 只是示例)。至少需要一个。
- `tenantPins` 为 `methods` 中的 OIDC 连接指定它接受的 Entra 租户 id:通过该连接的登录,只有当 id_token 的 `tid` 是其中之一时才会成功(不区分大小写)。租户在规则中写明,绝不会被查询。
- `hostedDomainPins` 列出 `methods` 中只接受 `hd` 为组织某个已验证域名的 id_token 的 OIDC 连接。个人 Google 账户没有 `hd`,会被拒绝。

固定值读取的是 id_token 的声明,因此只有 OIDC 连接可以带有固定值:在 SAML 连接上设置固定值会得到 `400 invalid_pin`。将某个连接移到另一个组织，实际上会使它从原组织的规则中移除，原组织的地址通过它登录会被拒绝，因此请先设置好新规则。

### 哪条规则适用于某个地址 {#which-rule-holds-an-address}

一个地址受这样一个组织的规则约束:该组织的**已验证**域名与地址的域名匹配得最长,标签从右向左逐级向上查找:`p@eng.acme.com` 先受已验证的 `eng.acme.com` 约束,然后才轮到已验证的 `acme.com`。只有设置了规则的组织才参与,未验证的域名不覆盖任何人,无论组织是否启用,规则都生效。没有规则的地址不受限制。

每个进程都保存一份组织规则和已验证域名的快照,当它的存在时间超过 `Cache:SignInRulesCacheSeconds`(默认 `30`,见[配置](configuration))时重建;两次重建之间,登录不会读取组织存储。本进程对组织的写入会立即丢弃快照;另一个实例的更改会在这段时间内显现。重建失败会使需要它的登录失败,而不是把它当作没有任何规则来判断。

### 拒绝时会说什么 {#what-a-refusal-says}

规则不允许的方式会被拒绝,代码为 `sign_in_method_not_allowed`,并附带一条 `error_description`,以显示名称列出允许的方式:"Your organization requires you to sign in with Acme Entra, a passkey or your email and password."(API 的响应是英文)。连接排在最前,然后是通行密钥,然后是密码。规则允许的连接,如果其令牌并非来自固定的租户或托管域名(或根本不带 `tid` 或 `hd`),会以 `sign_in_account_not_managed` 和 "Your organization requires you to sign in with your organization's Acme Entra account." 被拒绝。响应包含 `allowedMethods`,登录应用会显示它自己对该代码的翻译。见[认证 API](auth-api#sign-in-rule-refusals)。

### 规则在哪里执行 {#where-a-rule-is-enforced}

| 入口 | 计为 | 拒绝的形式 |
|---|---|---|
| `POST /api/auth/login` | `password` | `403`,在 `sso_required` 检查之后、密码检查之前,因此错误的密码得到的响应与正确的密码相同 |
| `POST /api/auth/mfa/passwordless/complete` | `passkey` | `403`,在 `sso_required` 检查之后 |
| OIDC 回调 | 该连接,及其 `tid` 和 `hd` 固定值 | 带着错误的重定向,错误以 `?error=<code>` 到达登录应用(使用 `idp_hint` 时，或登录被路由到某个组织的连接时，到达应用本身),发生在创建即时用户之前 |
| SAML ACS | 该连接 | 同样的重定向,发生在创建用户之前 |
| `POST /api/auth/register` | `password` | 恰有一种外部方式被允许时,为指向该连接的 `409 sso_required`,否则为 `403` |
| `POST /api/auth/forgot-password`、`POST /api/auth/reset-password` | `password` | `403`,并且不发送任何邮件 |

规则通过已存储用户的地址查找(如果有这个用户),否则通过登录带来的地址查找;拒绝不会留下任何东西:既没有用户,也没有会话。密码重置在兑换令牌时检查:在规则之前发出的重置链接或邀请,在规则之后会被拒绝,密码保持不变,令牌也不会被消耗。接受邀请要经过密码重置,因此规则同样覆盖被邀请的人。

规则对[已变更地址](scim#a-change-of-address)尚未得到证明的账户同样适用。如果规则不允许使用密码,则不会发送重置链接,公司登录或通行密钥登录被拒绝时返回 `address_changed_contact_admin`:由公司登录来证明该地址,或由管理员确认它。

### 会话会被再次检查 {#a-session-is-checked-again}

会话会记住它是如何登录的:它的 cookie 带有一个 `sign_in_method` 声明(`password`、`passkey`、连接 id,或者管理员签发的令牌上的 `urn:authagonal:admin-token`;id 为 `password` 或 `passkey` 的连接则带有 `urn:authagonal:connection:password` 或 `...:passkey`,任何规则的列表都不会列出它,因此规则会拒绝它,并且它绝不会被算作内置方式),这个声明绝不会进入任何令牌。完成登录的 MFA 步骤会保留它所完成的方式,因此用 TOTP 完成的密码登录仍是 `password`。早于该声明的 cookie,如果有 `upstream_connection_id`,就按该连接计,否则按 `password` 计。

- **在 `/connect/authorize` 处**,如果 cookie 会话的方式已不再被规则允许,或其联合的 `tid` 或 `hd` 不再通过固定值,该会话会被登出并视为未登录:`prompt=none` 时为 `login_required`,否则进入登录应用,请求未给出时以用户的地址作为 `login_hint`。方式仍然通过的会话不受影响。从 `Authagonal.Protocol` 提供 authorize 的主机,会从 `UserStoreOidcSubjectResolver.ResolveAsync` 得到同样的响应,它以 `OidcRejection.LoginRequired` 拒绝。
- **在刷新时**,`ResolveRefreshAsync` 以 `OidcRejection.AccessDenied` 拒绝;这会拒绝该次刷新(`400 invalid_grant`)但不撤销授权,因此规则再次允许该会话的方式时,会话就回来了。方式以 `OidcSubject.SignInMethod` 随授权携带,固定值所读取的联合 `tid` 和 `hd` 则以 `OidcSubject.SignInTenantId` 和 `OidcSubject.SignInHostedDomain` 与之并行携带,它们都绝不会进入令牌。设备授权沿用批准它的会话的这些值。
- **在设备批准时**(`POST /api/auth/device/approve`),批准的 cookie 会话会像在 `/connect/authorize` 处一样被检查:方式或固定值不再通过的会话会被登出,并以 `401 not_authenticated` 应答,如同没有会话的调用方,设备代码保持未批准。
- **管理员签发的令牌**(`POST /api/v1/token`)被标记为 `urn:authagonal:admin-token` 并获得豁免:没有人登录,因此没有什么可检查的。

代码兑换不会被再次检查,因为代码是由刚刚检查过的 authorize 签发的。

### 注册域名 {#registration-domains}

租户级的 OIDC 或 SAML 连接可以给出 `registrationDomains`,即其持有者在注册时被引导到该连接的邮箱域名。这样,"这家公司的所有员工都通过其 Microsoft 连接注册"之类的策略就成了配置(`["acme.com", "acme.co.uk"]`)。它只在注册时生效,并且在组织规则之后:先由组织的规则决定,允许密码的规则会让该地址注册,不论连接怎么说。列出的域名覆盖其子域名,最长匹配优先,并且与 `allowedDomains` 不同,它绝不会拒绝密码登录。响应是登录自己的 `409 sso_required`,其中的 `redirectUrl` 带着该地址作为 `loginHint`。组织自己的连接不能带有这项设置(`400 invalid_request`)。

### sign-in-methods 查询 {#the-sign-in-methods-lookup}

`GET /api/auth/sign-in-methods?email=` 是匿名的,回答某个地址可以使用哪些方式,这样登录应用就只显示这些方式,并附上一条说明组织限制了成员登录方式的提示。它只读取地址的域名,绝不会说明账户是否存在。见[认证 API](auth-api#sign-in-methods)。

这里的端点同样很薄:`OrganizationSignInRulesOperations` 有 `GetSignInRulesAsync`、`SetSignInRulesAsync` 和 `ClearSignInRulesAsync`,`AddDomainAsync` 接受可选的 `verified`。`SignInRuleService` 是每个入口都会询问的唯一位置:`FindAsync`、`EvaluateAsync` 和 `EvaluateRegistrationAsync` 负责判断,`GetSignInMethodsAsync` 回答查询。以其他途径写入组织的主机,要调用 `Invalidate()`,或者等待快照过期。

## 审计操作 {#audit-actions}

每次写入都通过 `IAuditLogger`,实体类型为 `organization`(最后两项为 `user`),操作者为调用的管理员的 subject（[复查](#re-checking-a-verified-domain)以 `system:domain-recheck` 写入）。

| 操作 | 写入时机 | 详情 |
|---|---|---|
| `organization.created` | 创建组织 | slug |
| `organization.updated` | 更新组织 | slug |
| `organization.deleted` | 删除组织 | slug |
| `organization.member.added` | 添加成员 | `user=<userId>` |
| `organization.member.updated` | 成员的状态或角色改变 | `user=<userId>` |
| `organization.member.removed` | 移除成员 | `user=<userId>` |
| `organization.member.invited` | 邀请创建了 `invited` 成员关系 | `user=<userId>` |
| `organization.member.joined` | `invited` 成员关系在邮箱确认时变为 `active`(操作者为该用户) | `user=<userId>` |
| `organization.domain_added` | 申领域名 | `domain=<domain>` |
| `organization.domain_verified` | 域名通过证明 | `domain=<domain>` |
| `organization.domain_missed` | 首次发现已验证域名的记录缺失 | `domain=<domain>` |
| `organization.domain_lapsed` | 域名失效，不再自动接纳成员 | `domain=<domain>` |
| `organization.domain_recovered` | 复查重新找到缺失的记录，或验证解除了失效 | `domain=<domain>` |
| `organization.domain_removed` | 释放域名 | `domain=<domain>` |
| `organization.sign_in_rules_set` | 设置了登录规则 | `methods=<ids> tenantPins=<n> hostedDomainPins=<n>` |
| `organization.sign_in_rules_cleared` | 清除了登录规则 | slug |
| `organization.scim_settings_set` | 设置了 SCIM 设置 | `externalTenants=<issuer/tenant,...> roleMap=<n> defaultRole=<role> groupRoles=<n>` |
| `organization.scim_settings_cleared` | 清除了 SCIM 设置 | slug |
| `scim.organization_member_added` | SCIM 目录添加了成员 | `<userId>` |
| `scim.organization_member_linked` | SCIM 目录关联了成员 | `<userId>` |
| `organization.backfill` | 非试运行的回填 | `organizationsCreated=<n> membershipsCreated=<n>` |
| `user.invited` | 邀请某人 | 本地部分被遮蔽的地址(`***@acme.com`) |
| `user.invite_resent` | 重新发送邀请 | 同上 |

上面的各行通过 `AuditEntry`（`Authagonal.Core.Services`）写入，它把某一行所涉及的组织作为独立字段 `OrganizationId` 携带。参见[按组织划分的审计行](#audit-rows-by-organization)。`scim.` 行的操作者是 SCIM 凭据，[组织范围的 SCIM](scim#audit-and-events) 还会写入更多这样的行。

### 按组织划分的审计行 {#audit-rows-by-organization}

`IAuditLogger` 有一个默认接口成员 `LogAsync(AuditEntry entry, CancellationToken ct = default)`，它原样转发给六个参数的 `LogAsync(actor, action, entityType, entityId, detail, ct)`。`AuditEntry` 为 `{ Actor, Action, EntityType, EntityId, Detail, OrganizationId }`。库写入的每一条涉及某个组织的审计行，都通过这个新成员写入并设置 `OrganizationId`：上面的 `organization.*` 操作（包括邀请写入的 `organization.member.invited` 和激活写入的 `organization.member.joined`）、`scim.organization_member_added` 行和[组织范围的 SCIM](scim#audit-and-events) 的其他行，以及绑定到某个组织的连接或令牌的 SSO 连接行和 SCIM 令牌行（`saml_connection.created`、`saml_connection.updated`、`saml_connection.deleted`、`oidc_connection.created`、`oidc_connection.updated`、`oidc_connection.deleted`、`scim_token.created` 和 `scim_token.revoked`），未绑定时 `OrganizationId` 为 null。有两行不带组织：跨越多个组织的 `organization.backfill`，以及涉及用户本人的 `user.invited`（组织自己的那一行在同一次调用中写入）。`user.invite_resent` 带有待处理邀请所属组织的 id；没有唯一的待处理组织时则不带。

重写该成员的日志记录器可以按组织存储和读取这些行；只实现六个参数方法的日志记录器，收到的每一行与以前完全相同，所以什么都不改的主机看不到任何变化。库自身不保存审计行，因此按组织读取它们是主机的日志记录器的事。对于库自己存储的内容，参见[读取组织的事件](#reading-an-organizations-events)。

## 组织事件 {#organization-events}

需要让自己的数据（席位、计费、谁能做什么的缓存）与组织保持同步的主机，可以让库把每一次变更通知给它。对组织、其成员资格或其域名的每一次变更，无论由什么引起（Admin API、邀请及其激活、自动成员资格、组织范围的登录、SCIM、已删除账户的清除，或主机对 `OrganizationOperations` 或各存储的调用），都会先记录在主机自己的存储中，再交给主机注册的接收器（sink）。只记录域名最近一次找到或缺失时间的复查不会触发任何事件；失效及其解除会触发 `organization.updated`。

**事件默认关闭，直到主机启用。** 没有下面的调用，就不会记录、装饰或分发任何东西，不会创建任何表，组织的行为与从前一样。

### 启用事件 {#turning-events-on}

实现 `IOrganizationEventSink`（`Authagonal.Core.Services`），并用 `AddAuthagonalOrganizationEvents<TSink>` 注册：

```csharp
public sealed class SeatSink(ISeatLedger seats) : IOrganizationEventSink
{
    public Task DeliverAsync(OrganizationEvent evt, CancellationToken ct)
        => seats.ApplyAsync(evt, ct);   // throw to have the event offered again
}

builder.Services.AddAuthagonal(builder.Configuration);
builder.Services.AddAuthagonalOrganizationEvents<SeatSink>(o =>
{
    o.RetryMaxDelay = TimeSpan.FromMinutes(1);
});
```

**调用顺序很重要。** 请在 `AddAuthagonal`（或 `AddAuthagonalCore`）以及存储提供程序的注册之后调用。它会装饰此刻已注册的 `IOrganizationStore` 和 `IOrganizationMembershipStore`（各取最后一次注册，无论生命周期如何），因此在调用之后才注册的存储不会被捕获。如果缺少其中任何一个存储，它会抛出指明此顺序的 `InvalidOperationException`；如果被调用两次，也会抛出。它以 scoped 方式注册接收器（每个分发轮次使用新的作用域），以单例方式注册已配置的 `OrganizationEventOptions`（事件路由和其他组件正是通过它是否存在来判断事件是否已启用），把分发器注册为托管服务，并且仅在存储提供程序没有注册时才注册内存中的 `IOrganizationEventStore`；内存存储会随进程丢失事件，因此请使用能保留事件的提供程序（参见[事件存放在哪里](#where-events-are-stored)）。

**组织存储必须能在请求之外工作。** 事件适用于组织存储在请求之外也能解析到相同数据的主机。分发器在没有请求的后台作用域中解析这些存储，因此按当前请求选择租户的存储会导致待处理条目针对错误的租户解析，或没有租户。

`OrganizationEventOptions` 有五项设置，均为 `TimeSpan`，均须为正，且 `RetryMaxDelay` 不得短于 `RetryInitialDelay`：

| 设置 | 默认值 | 含义 |
|---|---|---|
| `PendingTimeout` | 30 秒 | 一次已声明但始终未提交的写入，要多久之后分发器才根据存储的当前状态来解决它 |
| `PollInterval` | 2 秒 | 分发器查找待处理工作的频率 |
| `RetryInitialDelay` | 1 秒 | 接收器对某个事件抛出异常后，再次提供该事件之前的等待时间；同一事件每再失败一次就翻倍 |
| `RetryMaxDelay` | 5 分钟 | 对同一事件两次尝试之间的最长等待时间 |
| `Retention` | 30 天 | 已送达的事件自其 `OccurredAt` 起保留多久，之后才被清除；至少 1 小时 |

`PollInterval` 最长为 1 天，另外四项最长为 36500 天；超过此值时注册会被拒绝，小于 1 小时的 `Retention` 也会被拒绝。

### 事件 {#the-event}

`OrganizationEvent`（`Authagonal.Core.Models`）携带：

| 属性 | 含义 |
|---|---|
| `Id` | 唯一，并且同一事件每次重新送达时都相同 |
| `Type` | 下面十种类型之一（`OrganizationEventTypes` 的常量） |
| `OrganizationId` | 变更所属的组织。始终设置 |
| `Version` | 变更后主体的版本：对每个主体严格递增，允许有空缺。[恢复备份](backup-restore)会使其回退 |
| `OccurredAt` | 事件所携带的状态在写入之后从存储中读回的时间 |
| `Organization` | 组织的字段，出现在 `organization.*` 和 `organization.domain.*` 事件上 |
| `Membership` | `UserId`、`Status`、`Roles` 和 `GroupRoles`，出现在 `organization.member.*` 事件上。`EffectiveRoles()` 给出实际生效的角色 |
| `Domain` | `Domain` 和 `VerifiedAt`，出现在 `organization.domain.*` 事件上 |

**主体**是一个组织（以其 id 标识）或一个成员资格（以组织 id 和用户 id 标识）。版本按主体计数：组织的事件共用一个计数器，每个成员的事件各用一个。

| `Type` | 触发时机 | 携带 |
|---|---|---|
| `organization.created` | 创建组织时 | 变更后的 `Organization` |
| `organization.updated` | 组织的某个字段变化、添加了域名，或域名的字段变化时（包括被取消验证或重新盖章的 `VerifiedAt`） | 变更后的 `Organization` |
| `organization.deleted` | 删除组织时 | 删除前的 `Organization` |
| `organization.member.invited` | 成员资格变为 `invited`（来自不存在、`active` 或 `suspended`）时 | 变更后的 `Membership` |
| `organization.member.joined` | 成员资格变为 `active`（来自不存在、`invited` 或 `suspended`）时 | 变更后的 `Membership` |
| `organization.member.suspended` | 成员资格变为 `suspended` 时 | 变更后的 `Membership` |
| `organization.member.removed` | 删除成员资格时，或目录将其标记为 `removed` 时 | 移除之前的 `Membership` |
| `organization.member.roles_changed` | 实际生效的角色集合（`EffectiveRoles()`）变化而状态不变时 | 变更后的 `Membership` |
| `organization.domain.verified` | 域名的 `VerifiedAt` 从 null 变为有值，或添加了已验证的域名时（同时也触发 `organization.updated`） | 变更后的 `Organization`，以及已验证的 `Domain` |
| `organization.domain.removed` | 从组织中移除域名时 | 变更后的 `Organization`，以及移除之前的 `Domain`（之后没有状态） |

这些是事件类型，不是审计操作：`organization.domain_verified` 是域名验证写入的审计行，`organization.domain.verified` 是事件。

一次变更触发哪种类型，由一次存储写入前后的状态决定。同时更改角色的状态变更只触发状态事件，该事件携带新的角色。不改变任何内容的写入不触发任何事件。例外情况：如果在某次写入进行期间，另一个实例写入了同一组织或成员身份，那么即使这次写入本身没有改变任何内容，它也会触发一个携带已存储状态的事件，以免另一个实例的事件成为最终结果。对组织的一次写入可以同时触发 `organization.updated` 和域名事件；只包含域名验证或移除（以及 `UpdatedAt`）的写入只触发这些域名事件；只改变 `UpdatedAt` 的写入不触发任何事件。域名按名称匹配，`CreatedAt` 和 `UpdatedAt` 属于记账信息，比较时会忽略。

### 送达保证 {#delivery-guarantees}

- **先记录，后送达。** 事件在接收器得知之前就写入事件存储，并且只有在变更本身已存储之后才会交出。失败的写入，或进程在中途终止的写入，不会产生事件，除非存储的状态确实改变了：过了 `PendingTimeout` 之后，分发器会把组织或成员资格的当前状态与写入前的状态比较，若不同则记录一个事件。
- **至少一次。** 只有 `DeliverAsync` 返回之后，事件才被标记为已送达。抛出异常的接收器会在一段等待（`RetryInitialDelay`，翻倍直至 `RetryMaxDelay`）之后再次收到同一事件，后面的事件在它之后等待。没有事件会被跳过，所以没有事件会丢失；存储会把已送达的事件保留 `Retention`。
- **按提交顺序。** 事件由单个分发器按其在存储中的提交顺序逐个送达。配置了集群时，只有领导者分发。未配置时每个实例都分发，这可能把一个事件送达两次，但绝不会丢失事件。
- **可能送达两次。** 接收器接收事件之后、标记为已送达之前发生崩溃，或发生故障转移，或第二个实例，都会再次送达它，`Id` 相同。

并发写入方对同一主体的写入会得到递增的版本，无论哪个事件先到达消费方，最高版本都携带最新存储的状态。

### 在消费方应用事件 {#applying-events-in-a-consumer}

请把 `DeliverAsync` 视为幂等的。跳过 `Id` 已经应用过的事件，并为每个主体保留已应用的最高 `Version` 对应的状态；同一主体上版本较低或相等的事件是较旧的状态，不会改变任何内容。这样无论事件重复到达还是乱序到达，消费方都停留在最新状态。版本号可能跳号，且在恢复备份之前只会增加，因此切勿等待缺失的版本号。

**恢复备份会使版本回退。** 恢复备份会把版本与其余数据一起还原到备份时的值，之后的更改从该值继续编号，因此可能小于或等于您已记录的最高版本。恢复之后，请丢弃已应用版本的记录，重新读取组织和成员的当前状态，然后再应用后续事件。

```csharp
public async Task DeliverAsync(OrganizationEvent evt, CancellationToken ct)
{
    var subject = evt.Membership is { } m ? $"{evt.OrganizationId}/{m.UserId}" : evt.OrganizationId;
    if (!await ledger.TryAdvanceAsync(subject, evt.Version, ct)) return;   // already applied, or older

    switch (evt.Type)
    {
        case OrganizationEventTypes.MemberRemoved:
            await seats.ReleaseAsync(evt.OrganizationId, evt.Membership!.UserId, ct); break;
        case OrganizationEventTypes.MemberJoined:
        case OrganizationEventTypes.MemberRolesChanged:
            await seats.SetRolesAsync(evt.OrganizationId, evt.Membership!.UserId, evt.Membership.EffectiveRoles(), ct); break;
        // ...
    }
}
```

这里的 `TryAdvanceAsync` 是主机自己的方法：对主体已应用的最高版本做一次原子的比较并设置。移除或删除携带的是此前的状态，请把它作为删除来应用，并记住其版本，这样稍后到达的该主体的较旧事件就不会把它恢复。

### 事件存放在哪里 {#where-events-are-stored}

每个提供程序把事件保存在自己的存储中，实现 `IOrganizationEventStore`（`Authagonal.Core.Stores`）：Azure Table Storage 在 `Authagonal.AzureProvider` 中，DynamoDB 在 `Authagonal.AwsProvider` 中，Postgres 和 SQLite 在 `Authagonal.SqlProvider` 中。存储保存待处理条目、每个主体的版本计数器、带有送达标记的已提交事件，以及整个存储共用的提交序号。版本计数器通过一次原子写入递增（Azure 上是带 ETag 检查的更新，DynamoDB 上是带 `ADD` 的 `UpdateItem`，SQL 上是单条 `UPDATE` 语句），事件的提交按其 `Id` 是幂等的。

**只有在启用事件时才会创建它的表。** 每个提供程序把事件存储与其组织存储一起注册，但只在首次使用时才创建该存储的表，而首次使用只由装饰器和分发器触发。从不调用 `AddAuthagonalOrganizationEvents` 的主机，不会得到新表、装饰器或托管服务。拥有自己存储的主机实现该接口，并在调用之前把它注册为单例。

### 读取组织的事件 {#reading-an-organizations-events}

`GET /api/v1/organizations/{id}/events?cursor={cursor}&limit={limit}` 返回组织已记录的事件，最新的在前（与提交顺序相反，从不按 `OccurredAt` 或 `Version` 排序），形式为 `{ "items": [...], "nextCursor": "..." }`，分页方式与[列出成员](admin-api#list-members)相同，受同一管理员授权保护。未启用事件时返回 `404`。参见 [Admin API](admin-api#list-organization-events)。未启用事件时的 `404` 携带错误 `organization_events_not_enabled`。已删除组织的事件在被清除之前仍可读取，最新的在前；只有既没有组织、没有游标也没有事件的 id 才返回 `organization_not_found`。

## 组织范围的角色 {#organization-scoped-roles}

`OrganizationMembership.Roles` 保存用户在该组织**之内**拥有的角色。这些名称来自租户现有的角色目录：ISV 只需声明一次“Auditor”，每个客户都可以把它授予自己的人员。

```csharp
membership.Roles = ["Auditor", "Site Manager"];
```

`OrganizationMembership.GroupRoles` 保存组织的 [SCIM 组](scim#groups)授予的角色。它单独保存，因此保存 `Roles` 永远不会让某个组授予的角色变成永久角色。`EffectiveRoles()` 是两者之和，本节中凡提到角色之处，生效的都是它。

它们会与用户直接分配的角色以及通过 SCIM 组成员资格授予的角色一起并入 `roles` 声明，并受同一个 `roles` 作用域限制。资源服务器无需知道某个角色是在租户范围还是按组织授予的，但它**必须**在读取 `roles` 的同时读取 `org_id`，因为同一个角色名称现在的含义是“在这个组织中”。

有四条规则对其加以约束：

- **只有被显式选中的组织才贡献角色**：即由 `organization` 参数或只含一个条目的客户端限制指定的组织。从 `AuthUser.OrganizationId` 继承而来的组织不贡献任何角色，这与成员资格检查的不对称性相同。
- **只有 `active` 成员资格才贡献角色。**已邀请但未接受的成员或被暂停的成员不授予任何角色，正如他们不授权任何东西一样。
- **角色永远不会跨越组织。**角色从以所选组织为键的成员资格行中读取，因此在一个组织中持有的角色不可能出现在为另一个组织签发的令牌中。
- **保留前缀会被剥离。**以 `tenant:` 或 `platform:` 开头的角色会在合并时被丢弃，并以 Warning 级别记录日志。成员资格行是客户范围的数据，因此一个能够授予 `tenant:admin` 的成员资格，会把“可以管理我自己的组织”变成“可以管理整个租户”。直接分配的角色和租户级的 SCIM 组→角色映射（它从不读取组织的组）不受影响：它们由运维人员通过经过身份验证的管理界面写入，而这正是成员资格行所不具备的权限。

每次刷新轮换时都会从成员资格行重新读取角色，因此对角色的修改会在下一次刷新时到达活跃会话。

租户范围的角色会与组织的角色**合并**，而不是被其替换：`tenant:admin` 是门户权限，在选中某个组织后依然保留。

### Member、Administrator 和 AccountOwner {#member-administrator-and-accountowner}

组织里有普通成员、管理员和所有者的应用在这里保存这些角色，无需自己的角色模型：角色名 `Member`、`Administrator` 和 `AccountOwner` 与其他组织范围的角色一样写入 `OrganizationMembership.Roles`，并按上述四条规则进入为该组织登录的成员的 `roles` 声明。

```csharp
membership.Roles = ["AccountOwner"];
```

库不赋予这三个名称任何自身的含义：它不校验它们，不给它们排序，也不会让其中一个隐含另一个，因此需要同时持有 `Administrator` 和 `AccountOwner` 的成员，两者都要写在列表里。每个角色允许做什么，由资源服务器决定。通过 [Admin API](admin-api#update-member)（或任何其他写入方）更改成员的角色时，只要已启用[事件](#organization-events)，就会触发 `organization.member.roles_changed`。

### 授权时受角色限制的作用域 {#role-gated-scopes-at-authorize}

带有 `Scope.AllowedRoles` 的作用域只授予持有其中某个角色的用户。在 `/connect/authorize` 上，检查依据该授权码的令牌将在 `roles` 中携带的角色进行：账户自身的角色；仅当某个组织**被显式选中**（`organization` 参数、组织范围的 SSO 连接，或恰好限制为一个组织的客户端；参见[优先级](#precedence)）时，才加上 SCIM 组映射授予的角色以及该组织中 `active` 成员资格的角色。未选中任何组织时，检查只依据账户自身的角色。因此，限制为 `Administrator` 或 `AccountOwner` 的作用域，在授权时会授予在所选组织中持有该角色的成员，与刷新时已有的做法一致。同样适用上述四条规则：从 `AuthUser.OrganizationId` 继承而来的组织不贡献任何角色，受邀或已暂停的成员不贡献任何角色，已禁用的组织或客户端不能使用的组织不贡献任何角色，带保留前缀的角色会被去除。第二条规则有一个例外：对于[自动成员资格](#verified-domains-and-automatic-membership)将在主体解析时让其加入的用户，缺失或 `invited` 的成员资格，计入加入后那一行将携带的角色（缺失的行没有，受邀的行为被提供的角色），这些角色在内存中计算且从不写入，因此检查与令牌不会不一致。

这次查询只读。只有当账户自身的角色已经使某个请求的作用域落空时才会执行，因此作用域中没有列出任何组织角色的主机不会多读任何内容，也看不到差别。它从不写入、拒绝或抛出异常：自动成员资格和各种拒绝仍保留在原处，即主体解析阶段。用户仍无资格获得的作用域会被丢弃；如果所请求的作用域无一保留，则以 `access_denied` 拒绝该请求。[设备流程](#device-flow)没有 `organization` 参数，也没有 SSO 连接，但恰好限制为一个组织的设备客户端会选中该组织（参见[优先级](#precedence)）；因此在设备的两道检查（批准界面和批准本身）中，与授权时一样，批准者的角色再加上 SCIM 组映射授予的角色以及其在该组织中 `active` 成员资格的角色。没有限制或限制为多个组织的设备客户端不选中任何组织，其检查只看账户自身的角色。

## 在授权请求中选择组织 {#selecting-an-organization-on-an-authorization-request}

发送 `organization`，值为组织的 slug 或 ID：

```http
GET /connect/authorize
  ?client_id=mobiom-web
  &response_type=code
  &redirect_uri=https://audit.example.com/callback
  &scope=openid%20profile
  &organization=international-sos
  &code_challenge=...&code_challenge_method=S256
```

该值必须匹配 `^[A-Za-z0-9._~-]{1,200}$`（RFC 3986 的非保留字符集）；其他任何值都会返回 `invalid_request`。它的解析方式取决于大小写：

- **含有任何大写字符 → 只按 ID 精确解析。**slug 只能是小写，因此这样的值不可能是 slug。如果仍将其转为小写后去查询 slug 索引，就相当于在问“是否有某个组织的 slug 恰好是这个 ID 的小写形式？”，如果真有，那么指定了某个 ID 的调用方就会被交给另一个客户。
- **全部小写 → 先按 slug，再按 ID。**它可能是两者中的任何一个，而依赖方通常发送的是 slug。这不会产生歧义，因为存储不允许 ID 和 slug 共用同一个值。

`org_slug` 和 `org_id` 被接受为别名：两者在其他提供方那里都有使用，而悄悄忽略本服务器没有选用的那一个，比两者都接受更糟。如果发送的两个参数指向*不同*的组织，会以 `invalid_request` 拒绝：这个请求同时表达了两种含义，无论服务器选择哪一个，依赖方得到的都会是另一个。重复发送三者中的任何一个都会被拒绝，理由与 `redirect_uri` 相同。

该参数在经过登录界面的往返后依然保留，因为整个授权 URL 会作为 `returnUrl` 传递。它也无需额外工作即可通过[推送授权请求](par)使用：PAR 端点会存储收到的每个字段，而 `/connect/authorize` 会读取推送的载荷而不是查询字符串。

### 优先级 {#precedence}

组织按以下顺序解析：

1. **刷新时，授权签发时所针对的组织。**
2. **[组织范围的 SSO 连接](self-service-sso#organisation-scoped-connections)为本次会话完成身份验证时所针对的组织。**这是这里唯一一个经过*证明*而非由调用方断言的来源：用户在一个恰好属于一个组织的 IdP 上完成了登录。指定了另一个组织的请求会以 `access_denied` 拒绝，而不是悄悄地为另一个组织签发。
3. **`organization` 参数。**
4. **`OAuthClient.RestrictedToOrganizationIds`，当它恰好只含一个条目时。**按客户部署的应用在注册时指定一次其组织，其依赖方根本无需发送任何参数。这正是大多数“每个客户一个实例”的产品所需要的形式。
5. **`AuthUser.OrganizationId`**：账户自身存储的组织。

规则 1-4 是*显式*选择，必须满足成员资格要求。规则 5 不要求成员资格：账户记录本身就是对归属关系的断言，如果再要求第二个断言，那么在对应组织被创建的那一刻，所有已有用户都会被锁在门外。`suspended` 或 `removed` 成员资格优先于账户记录；`invited` 则不然，因此账户上未被任何移除清除的 `OrganizationId` 对同时处于受邀状态的人仍然有效。`suspended` 或 `removed` 成员不会从 `AuthUser.OrganizationId` 继承任何内容（令牌不携带 `org_id`）；通过管理 API 或 `OrganizationOperations` 移除成员资格时，如果账户的 `OrganizationId` 指向该组织，也会一并清除，因为被删除的行无法与从未存在过的行区分开。直接通过 `IOrganizationMembershipStore` 删除成员资格行的宿主必须自行清除该字段。

移除成员时，账户会记录此次移除清除了什么。当此人的成员资格重新变为 `active` 时（经成员 API 或组织目录添加、在那里激活、经已验证的域名或组织自身连接登录加入，或接受邀请），`OrganizationId` 会被恢复，除非账户此后已被赋予其他值。以 `invited` 或 `suspended` 状态重新添加时，该字段保持为空，记录保留到那时为止。暂停只对其所在的组织有效：当一个旧值指代两个组织时，只要在其中之一拥有活跃成员资格，账户就仍可携带该值，从另一个组织移除此人也不会清除它。当对同一个人的添加和移除同时进行时，该字段以最后保留的成员资格为准：如果没有保留任何成员资格，账户就不再保留该组织。如果一个指代两个组织的旧值因从两个组织中移除而被清除，将此人重新加入任意一个组织即可恢复该值。

这些记录是账户的自定义属性。账户只为此人最近被移除的 20 个组织保留这些记录。对于更早的组织，重新添加不会恢复任何内容，其目录的创建请求返回 `409`。当账户的自定义属性放不下记录时（按存储形式的 JSON 超过 32,500 个字符，非 ASCII 字符按写入时的六字符转义计算；在使用字段加密的 Azure Table 上为超过 24,000 个字符）也是如此：移除照常进行但不记录，并写入一条警告日志，`OrganizationId` 仍会被清空，重新添加此人也不会恢复它。如果移除时取走的值已不再指代该组织，例如按显示名称与旧值对应的组织此后被重命名，账户会改为获得该组织的 id。

返回某个组织的[预配](provisioning)应用就是在分配该组织。没有 `OrganizationId` 的账户会采用应用返回的组织，尚未预配该用户的应用之后仍会被询问，例如当某个需要它的客户端首次被授权时。因此，仍为已移除成员返回该组织的应用会把标记重新加回去：请在那里也移除该成员。

在任何人完成身份验证之前（主域发现、登录页面的提供方列表、`/sso-check`），既没有用户也没有授权，因此只会单独解析规则 3、规则 4，然后是 `ITenantContext.OrganizationId`。参见[组织范围的连接](self-service-sso#organisation-scoped-connections)。

## 将客户端限制到组织 {#restricting-a-client-to-an-organization}

```csharp
client.RestrictedToOrganizationIds = ["org_7f3a"];
```

每个条目都必须匹配组织 ID 的形式 `^[A-Za-z0-9._~-]{1,200}$`；对于空的或格式错误的条目，管理 API 会返回 `400 invalid_request`，因为一个列出了任何 `organization` 参数都无法发送的 ID 的限制什么也匹配不到，而什么也匹配不到的限制会拒绝每一个请求。`null` 列表会被规范化为空列表。

空列表（所有现有客户端都是如此）表示不受限制。组织不在列表中的请求会以 `access_denied` 拒绝。只含一个条目的列表同时也会进行选择，即上文的规则 4。含有多个条目的列表只进行限制而不进行选择：请求仍必须指定其中一个，否则会以 `account_selection_required` 拒绝。

## 登录页面上的组织 {#organizations-on-the-login-page}

在任何人登录之前不存在用户，因此登录页面必须从请求本身得知它属于哪个组织。`PreAuthOrganizationResolver` 按下列顺序为登录页面完成这一解析；第一条指明组织的规则生效。

1. **具有权威性的宿主绑定。** 宿主已将请求的域名绑定到某个组织，并将该绑定标记为具有权威性（参见[将宿主绑定到组织](#pinning-a-host-to-an-organization)）。指向不存在的组织（例如已被删除）的绑定不算绑定：解析继续进行。登录页面对此保持静默；只有 `/connect/authorize` 和 `/connect/par` 上的强制检查才会记录警告。
2. **仅在 `/accept-invite` 上的 `organization`。**
3. **授权请求的组织**：`returnUrl` 查询字符串中的 `organization`、`org_slug` 或 `org_id`，或其 `request_uri` 所指向的已推送请求内部的这些参数；此时该请求的参数和客户端会取代外层的参数和客户端。
4. **已启用客户端的 `RestrictedToOrganizationIds` 中唯一的条目。**
5. **不具有权威性的绑定**，排在最后。

每个名称都先按 slug 解析，再按 id 解析，与[在授权请求中选择组织](#selecting-an-organization-on-an-authorization-request)相同。此解析不会检查组织是否已启用，因此已禁用组织的登录页面仍会显示其品牌配置；授权端点仍会拒绝该组织。任何失败都解析为没有组织，绝不会变成错误页面。

### 将宿主绑定到组织 {#pinning-a-host-to-an-organization}

宿主通过让 `ITenantContext.OrganizationIdIsAuthoritative`（默认接口成员，默认值为 `false`）返回 `true`，将它为请求解析出的组织标记为具有权威性。只有当该值为 `true` 且 `OrganizationId` 非空时，绑定才具有权威性。两者都未设置的宿主行为与以往一致：绑定排在最后，即上面的规则 5。

独立服务器无需编写代码。在 `Organizations:PinnedHosts` 下将每个主机名映射到组织的 **id**（不是 slug）：

```json
{
  "Organizations": {
    "PinnedHosts": {
      "login.acme.example": "org_7f3a"
    }
  }
}
```

或者不使用文件：

```bash
# environment
Organizations__PinnedHosts__login.acme.example=org_7f3a

# command line
--Organizations:PinnedHosts:login.acme.example=org_7f3a
```

主机名与请求的主机名比较时不区分大小写，端口会被忽略。匹配的条目会设置 `OrganizationId` 并使其具有权威性；没有条目或没有该配置节则不产生任何变化。不指向任何组织的 id 是悬空绑定，按上述方式处理。

### 具有权威性的绑定会强制执行什么 {#what-an-authoritative-pin-enforces}

在具有权威性的绑定下，`/connect/authorize` 和 `POST /connect/par`（不包括其他端点）被限定在所绑定的组织：

- 未指明组织（`organization`、`org_slug` 或 `org_id`）的请求会被加上 `organization=<所绑定的 id>`：加到查询字符串中；对于 PAR，则加到表单正文中。对于携带 `request_uri` 的授权请求，绑定会应用于它所指向的已存储请求的参数：未指明组织的请求以所绑定的组织继续，指明其他组织的请求则按下文所述被拒绝。这些参数名称的匹配不区分大小写。
- 通过 slug 或 id 指明所绑定组织的请求予以放行。
- 指明任何其他组织或不存在的组织的请求会被拒绝，且绝不会被重定向：

```http
HTTP/1.1 400 Bad Request
Cache-Control: no-store

{"error":"access_denied","error_description":"The requested organization is not available on this domain."}
```

- 仅当 PAR 的正文为 `application/x-www-form-urlencoded` 时才会读取；任何其他正文都会被拒绝。声明的长度超过 32 KiB 时交由端点处理，端点返回 413；未声明长度的正文最多读取 32 KiB，超过则拒绝。读取后会恢复正文。

在选定组织之后端点原本就会做出的拒绝（不是成员、客户端限制、组织已禁用）保持不变。

### 组织品牌配置 {#organization-branding}

`OrganizationBranding.Merge(JsonObject tenantBranding, Organization organization, ILogger logger)` 将 `Organization.BrandingJson` 逐字段合并到其下层的品牌配置之上。在登录页面上，下层是租户的品牌配置，若页面带有客户端的[品牌配置集](branding#branding-sets)，则再叠加该配置集。它返回一个新的 `JsonObject`，不会修改其输入。规则如下：

- 为 null 或缺失的键继承下层的值。
- 未知的键会被忽略。键的匹配不区分大小写。
- 某个键的值 JSON 类型错误时，仅该键保留下层的值。
- `languages` 会替换下层的列表，而不是合并。
- 格式错误或不是 JSON 对象的 `BrandingJson` 不做任何更改。
- 组织无法设置 `showRegistration`；它始终保留下层的值。

组织可以设置的键是登录应用的品牌配置选项（参见[品牌定制](branding)）以及五个电子邮件颜色（`emailBg`、`emailHeaderColor`、`emailCardBg`、`emailFooterColor`、`emailLogoBg`）。

### 登录启动载荷 {#the-login-boot-payload}

`LoginBootPayloadBuilder` 为登录页面执行一次解析并返回 `{ branding, providers, organization }`：合并后的品牌配置（先是租户的，再是客户端的[品牌配置集](branding#branding-sets)，最后是组织的）、该组织的提供商列表，以及形如 `{ id, slug, name }` 或 `null` 的 `organization`。`MapAuthagonalLoginFallback()` 提供登录应用的 `index.html`，并将该载荷以 `<script type="application/json" id="authagonal-boot">` 的形式内联在 `</head>` 之前；独立服务器会调用它。参见[品牌定制](branding#organisation-name)。

## 声明 {#the-claims}

在 ID 令牌和访问令牌上都有：

| 声明 | 值 | 作用域 |
|---|---|---|
| `org_id` | `Organization.Id` | 无；只要主体有组织就始终存在 |
| `org_slug` | `Organization.Slug` | 无；只要组织是一条真实记录就始终存在 |
| `org_name` | `Organization.DisplayName` | `profile` |

**`org_id` 和 `org_slug` 有意不受作用域限制。**它们是授权上下文，而不是个人资料数据：它们说明令牌可以代表哪个客户行事，而这正是多客户资源服务器首先要检查的内容，在它决定是否关心名称之前就要检查，而且往往是在一个根本没有请求个人资料的令牌上检查。如果受 `profile` 限制，一个只请求 `openid` 的纯 API 客户端会收到一个不带任何组织的令牌，这会被理解为“不属于任何人”：资源服务器要么拒绝一个合法的调用方，要么把该令牌视为不受范围限制，并用它提供所有客户的数据。第二种失败是悄无声息的，而它才是真正要紧的那一种。

不加限制地发布它们，并不会泄露客户端尚未确定的任何信息：组织是它选择的，或者它本身就被限制到某个组织。`org_name` 保留 `profile` 限制，因为它属于展示信息，不应据此做任何授权。

没有组织的账户不会发出这三个声明中的任何一个，因此以前不携带组织声明的令牌，现在仍然不携带。

这三个声明都是保留的：任何作用域的 `UserClaims` 列表和任何自定义用户属性都无法生成或覆盖它们。这一点对 `org_slug` 尤为重要，它是依赖方与其所服务的客户实例进行比较的稳定键。如果它可以由用户自行断言，那它就成了这次比较的答案。

如果账户携带的组织 ID 无法解析到任何记录，则只发出 `org_id`。没有 `org_slug` 表示“不存在 slug”，而绝不是“被隐藏”。

**在你的应用中验证 `org_id`：**

```csharp
var orgId = User.FindFirst("org_id")?.Value;
if (!string.Equals(orgId, ThisInstanceOrganizationId, StringComparison.Ordinal))
    return Results.Forbid();
```

## Userinfo、内省与令牌交换 {#userinfo-introspection-and-token-exchange}

**`/connect/userinfo`** 根据**所出示的令牌**而不是用户记录来返回 `org_id`、`org_slug`、`org_name` 和 `roles`。只要令牌携带 `org_id` 和 `org_slug`，且该组织对此人仍然成立（参见[刷新](#refresh)），就会返回它们，不受作用域限制，理由与它们在令牌本身上不受限制相同；`org_name` 需要 `profile`。一旦用户可能属于多个组织，这就是唯一可能正确的来源：账户只携带一个默认值，而令牌指明的是该授权实际签发时所针对的组织。个人资料字段（`email`、`name`、`phone_number`）则保持实时：它们是主体当前的详细信息，而这正是 userinfo 的用途。

因此，重新标记账户不会改变 userinfo 对已签发令牌的描述，而登录到组织 B 的用户也绝不会从那个在其 ID 令牌中写入了 B 的服务器那里被告知 `org_id` 是 A。

**`/connect/introspect`** 在令牌携带 `org_id` 和 `org_slug` 且该组织对此人仍然成立时会包含它们。自行验证 JWT 的资源服务器从令牌上读取它们；改用内省的资源服务器现在也能得到相同的答案。

**RFC 8693 令牌交换**会把 `org_id`、`org_slug` 和 `org_name` 从主体令牌带到交换后的令牌上，并依据**发起交换的**客户端的 `RestrictedToOrganizationIds` 对其进行检查：注册为服务某个客户的客户端，不能交换另一个客户的令牌，也不能交换完全不携带组织的令牌。由于 `org_id` 不受作用域限制，这项检查对于未带 `profile` 作用域签发的资源服务器令牌同样有效：在旧的限制方式下，这样的令牌看起来没有归属，受限客户端连自己的流量都会被拒绝。拒绝时返回 `invalid_target`，与该路径上其他目标策略的拒绝保持一致。交换是对现有会话的一种投影，而一个丢弃了其所代表组织的投影并不是范围更窄，而是失去了归属。宿主的 `ITokenExchangeSubjectTransformer` 仍可以有意地将交换重新绑定到另一个组织（这正是上下文绑定交换的用途），但它必须明确这样做。

转换器绑定的组织，即它放到主体上、且与主体交给它时所持有的组织不同的组织，是宿主的决定，而不取决于该组织对此人是否成立；交换得到的令牌会在 `org_bound_by_host` 声明中记录这一点。`/connect/userinfo` 和 `/connect/introspect` 按令牌所述报告这类令牌的组织，不做上述成员资格检查：即使该组织要求成员资格而此人并不具备，或者该 ID 没有对应的组织记录，也是如此。**结束已绑定的组织由宿主负责**：对成员资格或组织所做的任何操作，都不会把它从针对已签发令牌的答复中去掉，该令牌在过期或被撤销之前一直指明该组织。任何自定义属性、作用域声明、转换器属性或客户端都不能把该声明放到令牌上或从令牌上去掉，两个端点也都不会返回它。当转换器保持组织不变时，不会设置该声明。所绑定组织的 slug 和名称由转换器设置：凡是它按交给它时的原样保留下来的 `org_slug` 或 `org_name`，都不会出现在交换得到的令牌上。这是按值判断的，因此如果所绑定组织的名称与交给它的组织完全相同，令牌上就没有 `org_name`。角色和组保持交给它时的原样，包括在被换掉的那个组织中持有的角色和组，因此绑定另一个组织的转换器需要自行设置它们。对这类令牌再次进行交换不会带上该声明：会像对待任何主体令牌一样重新读取成员资格，因此对此人不成立的组织会在那里被去掉，除非转换器再次绑定它。

交换在组织方面给出的内容，仅限于此刻刷新主体令牌所能得到的内容，因此会重新读取成员资格。如果该用户此后在组织中被停用或被移除、组织被禁用或删除，或者组织要求持有成员资格才能获得令牌而该用户已不是成员，新令牌就不带 `org_id`、`org_slug` 和 `org_name`，受限于组织的客户端会以 `invalid_target` 被拒绝。账户不再拥有的角色和组会被去掉，仅向账户已不再拥有的角色开放的 scope 也会被去掉；指名请求这类 scope 会以 `invalid_scope` 被拒绝。这项检查是 `IOidcSubjectResolver.ResolveExchangeStandingAsync`：库自带的基于用户存储的解析器已实现它，使用自定义解析器的宿主也应实现，否则其交换会不经检查地从主体令牌复制这些声明。

## 刷新 {#refresh}

授权签发时所针对的组织会在每次刷新轮换中延续下去，并在每次轮换时重新检查。因此，以下三件事会在下一次轮换时生效，而不必等到刷新生命周期结束：

- 移除或暂停成员资格，
- 禁用组织（`Enabled = false`），
- 收窄客户端的 `RestrictedToOrganizationIds`。

**每一项都会拒绝刷新；但没有一项会撤销授权。**所出示的刷新令牌不会被消耗，令牌家族也保持完整，因此只要条件仍然成立，这条链就会一直被拒绝；条件一旦不再成立，就会立即恢复：恢复成员资格或重新启用组织，会让会话恢复，而无需重新登录。授权仍会按其自身的绝对生命周期过期。这与已停用用户的情形相同：当 `IsActive` 为 false 时，其刷新会被拒绝。

三者中的第一项有一个例外。关闭了 [`RequireMembershipForTokens`](#turning-the-membership-gate-off) 的组织不会因成员资格而拒绝任何请求：如果该组织是被显式选中的，那么对于之后被暂停或移除的人，新签发的令牌和刷新仍会指明该组织，但不带成员资格中的角色。只要记录中存在 `suspended` 或 `removed` 行，`/connect/userinfo` 和 `/connect/introspect` 就会省略该组织；如果移除时删除了该行，它们仍会返回该组织。

要真正结束会话，请撤销授权：使用刷新令牌调用 `POST /connect/revocation`，或在宿主端调用 `GrantRevocation`。禁用组织是一道关卡，而不是撤销。

而仅仅继承了账户组织的授权，会在每次轮换时重新推导，因此重新标记账户仍然会生效。暂停或移除同样如此：刷新成功，新令牌不携带 `org_id`。限定为两个或更多组织的客户端是例外：没有可推断的组织时，就无从在它们之间做出选择，在这种状态持续期间，刷新会以 `400 invalid_grant` 被拒绝。

暂停或移除不会改变已经签发的访问令牌：自行检查令牌的资源服务器在其过期之前会从中读取 `org_id`。`/connect/userinfo` 和 `/connect/introspect` 会像令牌交换一样重新读取成员资格，一旦组织对此人不再成立，就省略 `org_id`、`org_slug` 和 `org_name`，除非该组织是宿主[在令牌交换时绑定的](#userinfo-introspection-and-token-exchange)。令牌对此人仍然有效。对于已删除的账户，userinfo 会拒绝该令牌，内省仍将其报告为有效，但按同样的条件省略 `org_id` 和 `org_slug`。如果你的宿主有自己的 `IOidcSubjectResolver`，请在其上实现 `ResolveExchangeStandingAsync`。没有该方法时，userinfo 和内省会报告令牌中指明的组织，即使此人已在该组织中被暂停或从中移除。

**切换组织是一个新的授权请求**，而不是刷新。请带上不同的 `organization` 再次发送 `/connect/authorize`；现有会话会被复用，因此无需再次登录，并且会开始一个新的授权。不要指望刷新端点能更换组织：它没有用户代理，也没有同意环节，而授权记录的是针对其签发时所属组织而批准的作用域。

## 关闭成员资格检查 {#turning-the-membership-gate-off}

```csharp
organization.RequireMembershipForTokens = false;
```

默认开启。对于将组织用于品牌和路由而不是访问控制的部署，可以将其关闭：此时任何能够指定该组织的人都会获得该组织的令牌。成员资格只是参考性的组织并不构成边界；请慎重做出这一选择。

## 通过宿主钩子拒绝签发 {#refusing-an-issuance-from-a-host-hook}

`IAuthHook.OnTokenIssuingAsync` 会在 `authorization_code`、`refresh_token` 和 `device_code` 授权签发任何内容之前立即触发，并带有已解析的主体：

```csharp
public Task OnTokenIssuingAsync(TokenIssuanceContext context, CancellationToken ct = default)
{
    if (IsOffboarded(context.SubjectId, context.ClientId))
        throw new InvalidOperationException("This account is being offboarded.");
    return Task.CompletedTask;
}
```

抛出异常会以 `access_denied` 拒绝签发，并以异常消息作为 `error_description`；改为抛出 `ProtocolTokenException` 则可以指定你自己的 OAuth 错误。在刷新路径上，该检查在轮换**之前**运行，因此拒绝时所出示的刷新令牌不会被消耗，令牌家族也保持完整：“现在不行”并不等于“结束这个会话”。

它是一个默认接口成员，因此未重写它的现有 `IAuthHook` 不受影响。两个智能体签发路径（`client_credentials` 和令牌交换，各自带有智能体配置文件）会像以前一样触发它。

## 拒绝情况 {#refusals}

| 条件 | 错误 |
|---|---|
| 两个选择参数指向不同的组织 | `invalid_request` |
| 任一选择参数重复出现 | `invalid_request`（直接返回，不回传到 `redirect_uri`） |
| 指定的组织不存在 | `access_denied` |
| 组织已被禁用 | `access_denied` |
| 客户端不允许用于该组织 | `access_denied` |
| 用户不是活跃成员（显式选择时） | `access_denied` |
| 客户端服务多个组织，而请求未指定任何组织 | `account_selection_required` |

## 设备流程 {#device-flow}

设备授权没有可以携带参数的授权请求，因此会依次退回到客户端限制和账户默认值。必须固定到某一个组织的设备客户端，应在注册时使用只含一个条目的 `RestrictedToOrganizationIds`。

## 升级现有部署 {#upgrading-an-existing-deployment}

在组织存在之前，什么都不会改变。没有任何记录时：

- 任何请求都无法选择组织，
- 不会启用任何成员资格检查，
- 携带旧版 `OrganizationId` 的账户会继续从用户记录中发出 `org_id`，与以前完全相同，
- 没有组织的用户的令牌不携带这三个声明中的任何一个，
- 授权时受角色限制的作用域，仍只依据账户自身的角色过滤，与以前相同，
- 在主机调用 `AddAuthagonalOrganizationEvents` 之前，不会记录或送达任何组织事件，也不存在为事件准备的表。

由早期版本移除的成员资格会将账户的 `OrganizationId` 保留在原处，这样的账户无法与从未有过成员资格的账户区分开。要使其不再携带该组织，请以 `suspended` 状态重新添加该成员资格。

一旦你创建了组织，请在将客户端或依赖方指向某个组织**之前**先授予成员资格：显式选择要求活跃的成员资格，而如果某个客户的用户有记录却没有成员资格，就会被拒绝。

登录规则和注册域名在配置之前是关闭的。没有它们时,每次登录、注册和密码重置的响应都和以前一样,会话的 `sign_in_method` 声明不会改变任何令牌,之前存储的组织或连接读作没有规则、也没有注册域名。
