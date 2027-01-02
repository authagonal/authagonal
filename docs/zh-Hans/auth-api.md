---
layout: default
title: 身份验证 API
locale: zh-Hans
---

# 身份验证 API

这些端点为登录 SPA 提供支撑。它们使用 Cookie 身份验证（`SameSite=Lax`、`HttpOnly`）。

如果你要构建自定义登录界面，这些就是你需要对接的端点。

## 端点 {#endpoints}

### 登录 {#login}

```
POST /api/auth/login
Content-Type: application/json

{
  "email": "user@example.com",
  "password": "password123"
}
```

**成功（200）：**设置身份验证 Cookie 并返回：

```json
{
  "userId": "abc123",
  "email": "user@example.com",
  "name": "Jane Doe",
  "mfaAvailable": false
}
```

当客户端的 `MfaPolicy` 为 `Enabled` 但用户尚未注册 MFA 时，`mfaAvailable` 为 `true`（界面可以提供设置入口）；这种情况下还会包含一个 `clientId` 字段。

**需要 MFA（200）：**如果用户已注册 MFA，则**始终**会被质询，与发起请求的客户端的 `MfaPolicy` 无关（MFA 是用户/会话的属性，而不是客户端的属性）：

```json
{
  "mfaRequired": true,
  "challengeId": "a1b2c3...",
  "methods": ["totp", "webauthn", "recoverycode"],
  "webAuthn": { /* PublicKeyCredentialRequestOptions */ }
}
```

客户端应重定向到 MFA 质询页面，并调用 `POST /api/auth/mfa/verify`。

**需要设置 MFA（200）：**如果 `MfaPolicy` 为 `Required` 且用户尚未注册任何 MFA，或者（在任何策略下）账户已启用 MFA 但没有任何已确认的验证因素：

```json
{
  "mfaSetupRequired": true,
  "setupToken": "abc123..."
}
```

客户端应重定向到 MFA 设置页面。设置令牌通过 `X-MFA-Setup-Token` 请求头，向 MFA 设置端点证明用户身份。一旦账户已有验证因素，设置令牌就不能再更改登录方式：此时设置和确认调用会返回 `403 mfa_required`。

**错误响应：**

| `error` | 状态 | 说明 |
|---|---|---|
| `invalid_credentials` | 401 | 邮箱或密码错误。对于未知邮箱的响应有意保持完全相同（防止枚举）。 |
| `locked_out` | 423 | 失败尝试次数过多。会包含 `retryAfter`（秒）。 |
| `account_disabled` | 403 | 账户已停用（仅在密码正确后才会显示） |
| `address_changed` | 403 | 目录[修改了账户的地址](scim#a-change-of-address)，且新地址尚无人证明（仅在密码正确后才会显示）。`message` 会提示重置密码 |
| `email_not_confirmed` | 403 | 邮箱尚未验证（仅在密码正确后才会显示） |
| `password_change_required` | 403 | 密码正确，但用户必须先修改密码才能获得会话（仅在密码正确且通过任何 MFA 步骤之后才会显示）。响应正文包含一次性重置令牌 `resetToken`。见下文。 |
| `sso_required` | 409 | 该域名要求使用 SSO。`redirectUrl` 指向 SSO 登录。 |
| `sign_in_method_not_allowed` | 403 | 用户所在的组织不允许对此邮箱使用密码登录。响应还包含 `allowedMethods`(见[登录规则的拒绝](#sign-in-rule-refusals))。它在密码之前检查,因此错误的密码也会得到这个响应。 |
| `captcha_failed` | 400 | Turnstile 验证失败（仅在配置了 Turnstile 时出现；此时请求需要携带 `turnstileToken` 字段） |
| `email_required` | 400 | 邮箱字段为空 |
| `password_required` | 400 | 密码字段为空 |

**需要修改密码（403）：**被标记为需要修改密码的用户（从 `ChangePassword` 标志已设置的 Duende 源迁移而来的用户，参见[迁移](migration)），通过密码登录不会获得会话。在通过密码以及该用户已有或必须注册的任何 MFA 步骤之后，返回的响应为：

```json
{
  "error": "password_change_required",
  "resetToken": "base64url-token"
}
```

`resetToken` 的签发方式与忘记密码邮件中的令牌相同：以 `token` 的形式在 `POST /api/auth/reset-password` 兑换它。默认登录界面会将用户带到 `/reset-password?p={resetToken}&reason=password_change_required`，重置页面会说明他们为何来到这里。重置成功后会设置新密码并清除该要求；之后的登录就是普通登录。`POST /api/auth/mfa/verify`（见下文）以及 TOTP 和 WebAuthn 设置确认在完成密码登录时，也会返回同样的响应。SAML、OIDC 和通行密钥登录不受此限制。

### 注册账户 {#register}

```
POST /api/auth/register
Content-Type: application/json

{
  "email": "user@example.com",
  "password": "SecurePass1!",
  "firstName": "Jane",
  "lastName": "Doe"
}
```

创建新的用户账户并发送验证邮件。返回 `201 { "success": true, "userId": "..." }`。可选字段：`locale`（持久化保存在用户上的 BCP-47 标记）和 `customAttributes`（字符串映射）。

注册有意设计为**不暴露枚举信息**：如果该邮箱已注册，响应同样是中立的 `201`（附带一个一次性的 `userId`），而真正的所有者会收到一封登录/重置通知邮件。注册还按 IP 限流，超出时返回 `429 rate_limited`（时间窗口和上限可通过 `Auth:MaxRegistrationsPerIp` / `Auth:RegistrationWindowMinutes` 配置）。

受某个组织的[登录规则](organizations#sign-in-rules)约束、或属于某个连接的 `registrationDomains` 的邮箱地址,会在创建任何东西之前得到答复:规则排除密码且恰好允许一种外部方式时,或者没有规则约束该地址而某个连接拥有其域名时,为 `409 sso_required`,其中的 `redirectUrl` 以 `loginHint` 携带该地址;规则排除密码,且不允许任何外部方式或允许多种外部方式时,为[登录规则的拒绝](#sign-in-rule-refusals)中的 `403`。它只取决于地址的域名,因此不会泄露账户是否存在。

### 确认邮箱 {#confirm-email}

```
GET  /api/auth/confirm-email?token={token}
POST /api/auth/confirm-email?token={token}
```

使用验证邮件中的令牌确认用户的邮箱地址。`GET` 是邮件中可点击的链接：它显示一个一键页面，不做任何更改。页面上的按钮以 `POST` 提交令牌，浏览器随后被重定向到 `/login?email_confirmed=1`。调用 `POST` 的程序会收到 JSON（令牌也可以在 JSON 正文中以 `{ "token": "..." }` 的形式提供）；响应包含一个可选的 `appLink`（“继续前往应用”的目标）。完成[无密码账户认领](user-upgrade)的确认则改为引导用户选择密码：浏览器被重定向到 `/login/reset-password?p={token}`，JSON 响应通过 `setPasswordUrl` 给出该页面的完整地址（其他情况下为 `null`）。对于已经确认的账户，按下按钮不会用掉该链接(除非这次按下完成了无密码账户的认领)：在链接过期、账户地址变更或其他操作(例如密码重置)更改账户的安全戳之前，再次按下会接受当时尚未接受的邀请。

当注册来自某次登录时，浏览器被引导到的每个 `/login` 地址都会保留它：`continue_client` 指明客户端，`returnUrl` 保存要返回的请求，注册时有哪一项就带哪一项。超过 2048 个字符的 `returnUrl` 会被省略。这涵盖成功重定向、`error=` 重定向，以及一键页面的“已过期”和“已确认”响应上的登录链接。

### 提供方 {#providers}

```
GET /api/auth/providers
```

返回已配置的外部身份提供方列表（用于渲染 SSO 按钮）：

```json
{
  "providers": [
    { "connectionId": "google", "name": "Google", "type": "oidc", "iconUrl": null, "loginUrl": "/oidc/google/login" }
  ],
  "turnstileSiteKey": null
}
```

配置了 `AllowedDomains` 的连接会被**排除**：这些连接通过 `/api/auth/sso-check` 以先输入邮箱的方式进入，而不是通过按钮。配置了 Cloudflare Turnstile 时会设置 `turnstileSiteKey`（此时登录界面必须在登录/注册/密码请求中发送 `turnstileToken`）。

### 注销 {#logout}

```
POST /api/auth/logout
```

以与 `/connect/endsession` 相同的方式结束调用方的会话：向已注册 URI 的依赖方发送后端通道注销令牌，撤销为该会话签发的授权，并清除身份验证 Cookie。需要 Cookie 身份验证和同源请求。返回 `200`：

```json
{
  "success": true,
  "frontchannel_logout_uris": ["https://myapp.example.com/oidc/frontchannel"]
}
```

`frontchannel_logout_uris` 列出调用方应加载（通过隐藏的 iframe）的前端通道注销 URL，以便在浏览器中完成注销；如果没有任何客户端注册此类 URL，则为空。参见[前端通道注销](front-channel-logout)。

使用服务器端会话时，如果会话无法读取（存储故障或静态加密密码器故障），则不会注销任何内容：响应为 `503 temporarily_unavailable`，带 `Retry-After: 30`，Cookie 保留。`/connect/endsession` 和 SAML 注销端点以同样的方式响应。

### 忘记密码 {#forgot-password}

```
POST /api/auth/forgot-password
Content-Type: application/json

{
  "email": "user@example.com"
}
```

无论账户是否存在都返回 `200`（防止枚举），除非请求被拒绝：来自同一地址的请求过多（`429`）、在配置了机器人检查时未通过检查（`400`），或下述登录规则（`403`）。这些情况都与账户无关。如果用户存在且设有密码，或者目录[修改了账户的地址](scim#a-change-of-address)且尚无人证明，或者某次[无密码账户的认领](user-upgrade)已经确认但尚未选择密码，则发送重置邮件。如果密码重置[无法让人进入](scim#how-the-person-gets-back-in)，这样的账户不会收到任何邮件。

可选的查询参数 `returnUrl`（`POST /api/auth/forgot-password?returnUrl=...`）是用户正在离开的那次登录。默认登录界面会发送它。重置链接会将其沿用下去：

| 发送的 `returnUrl` | 重置链接附加 |
|---|---|
| 本服务器上的路径，或颁发者来源的绝对 URL，最多 2048 个字符，且不含 `request_uri`（推送的请求几分钟后即过期） | `&returnUrl=...` |
| 其他指定了 `client_id` 的值 | `&continue_client=...` |
| 其他任何值，或未提供 | 不附加任何内容 |

如果该地址所属组织的[登录规则](organizations#sign-in-rules)排除了密码,请求会以[登录规则的拒绝](#sign-in-rule-refusals)中的 `403` 被拒绝,并且不发送任何邮件。拒绝针对的是域名,因此仍然不会泄露账户是否存在。

### 重置密码 {#reset-password}

```
POST /api/auth/reset-password
Content-Type: application/json

{
  "token": "base64-encoded-token",
  "newPassword": "NewSecurePass1!"
}
```

| `error` | 说明 |
|---|---|
| `weak_password` | 不满足强度要求 |
| `invalid_token` | 令牌格式错误。或令牌已失效。这包括已停用的账户，以及在重置过程中密码、邮箱地址或第二因素被他人更改的账户：对方的更改保持有效，需要新的链接。如果打开链接时账户已处于停用状态，该链接不会被消耗：只要账户在链接有效期内重新启用，链接仍然可用。 |
| `token_expired` | 令牌已过期（默认有效期 60 分钟，可通过 `Auth:PasswordResetExpiryMinutes` 配置） |
| `concurrent_update` | 写入密码期间账户一直在变化（`409`）。未做任何更改，该链接仍可使用。 |
| `sign_in_method_not_allowed` | 已存储用户所在的组织不允许密码(`403`,带 `allowedMethods`)。它在兑换令牌时检查,因此也覆盖规则之前发出的链接,并且令牌不会被消耗。 |
| `address_changed_contact_admin` | 该地址的域名被[路由到某个连接](scim#how-the-person-gets-back-in)，而这个[地址被目录修改](scim#a-change-of-address)且尚无人证明的账户仍带有公司登录、通行密钥或第二因素（`403`）。不移除任何内容，令牌也不会被消耗。只有仍带有这三者之一的账户才会被拒绝。因此，在域名被路由之前重新发送过的邀请，其链接仍然可用，因为重新发送邀请时已经把这三者全部移除了。 |

在[目录修改了地址](scim#a-change-of-address)且尚无人证明的账户上，只有发到新地址的链接有效；任何其他令牌都是 `invalid_token`。兑换它时会先移除此前的密码、第二因素、通行密钥、公司登录和会话，然后设置密码并确认地址。

重置成功也会清除用户身上的 `password_change_required` 标志。

通过邮件发送的链接（用于重置密码或邀请），只有在账户仍使用收件地址时才能兑换：地址一旦更改，响应即为 `400 invalid_token`。早期版本发送的链接没有记录发往何处，仍按原来的方式使用。

### 会话 {#session}

```
GET /api/auth/session
```

已通过身份验证时返回当前会话信息：

```json
{
  "authenticated": true,
  "userId": "abc123",
  "email": "user@example.com",
  "name": "Jane Doe"
}
```

未通过身份验证时返回 `401`。

### 应用 {#apps}

```
GET /api/auth/apps
```

返回租户的应用链接，供账户页面的“返回应用”启动器使用：即已启用且拥有主页 URI 的客户端（优先使用 `initiateLoginUri`，其次是 `clientUri`）。每个条目为 `{ clientId, clientName, homeUri, logoUri, isDefault }`；恰好有一个应用被标记为默认（被标记的那个客户端，或唯一拥有主页 URI 的客户端）。需要 Cookie 身份验证。

### 个人资料（自助服务） {#profile-self-service}

```
GET   /api/auth/profile
PATCH /api/auth/profile
```

已通过身份验证的用户读取/更新自己的非敏感个人资料字段：`firstName`、`lastName`、`companyName`、`phone`、`locale`。值为 null 的字段保持不变；邮箱、密码、角色、活跃状态和组织在这里**不可**编辑。两者都返回个人资料 `{ email, emailConfirmed, firstName, lastName, companyName, phone, locale }`。`GET` 还会返回 `accountExport` 和 `accountErasure`，表示账户页面是否提供数据导出和账户删除（参见 [`Auth:ShowAccountExport` / `Auth:ShowAccountErasure`](configuration#authentication)）。如果 `PATCH` 与对账户的另一项更改相遇，它会在该更改之上重新应用；如果账户一直在变化，则返回 `409 concurrent_update`，且不写入任何内容。请求读取账户时的原值若原样发回，该字段保留另一项更改所设的值。

### 会话管理（自助服务） {#sessions-self-service}

```
GET    /api/auth/sessions
DELETE /api/auth/sessions/{sessionId}
POST   /api/auth/sessions/revoke-others
```

列出并结束已通过身份验证的用户自己的 SSO 会话。这些功能需要服务器端会话，而服务器端会话需要显式启用：在 `AddAuthagonal` 之后调用 `AddAuthagonalServerSideSessions(configuration)`（Azure Table Storage，读取 `Storage:ConnectionString` 或 `Storage:TableServiceUri`），或者注册你自己的 `ITicketStore` 和 `IUserSessionRegistry`。没有注册表时，`GET` 返回空列表，`revoke-others` 返回 `{ "revoked": 0 }`，`DELETE` 返回 `404 not_supported`。`DELETE` 和 `POST` 路由要求同源请求。如果浏览器的 Cookie 指向一个无法读取或解码的会话，该浏览器登录时会删除这个会话，因此旧 Cookie 的副本之后什么也打不开。登录过程不读取旧会话，并且最多等待删除 2 秒。即使删除失败或耗时更长，登录仍会成功：会记录一条警告，旧会话一旦可以读取，旧 Cookie 仍能打开它，直到它过期。如果旧会话属于另一个用户，其条目会保留在该用户的列表中，直到过期或被吊销。删除旧会话会把它的条目从列表中移除，但会保留它的授权：这些授权在过期之前一直有效，`POST /revoke-others` 或移除对应用的同意会结束它们。在可读取的会话之上登录同样会移除该会话，移除失败则登录失败。如果 2 秒后移除仍在进行，则让它继续完成，登录照常进行：在完成之前，旧 Cookie 仍可打开旧会话；若移除失败，则在该会话过期或被吊销之前一直可以打开。

`GET` 返回会话，按最近活动时间倒序排列：

```json
{
  "sessions": [
    {
      "sessionId": "...",
      "current": true,
      "createdAt": "2026-10-01T02:11:40+00:00",
      "lastSeenAt": "2026-10-04T05:30:12+00:00",
      "expiresAt": "2026-10-08T02:11:40+00:00",
      "ip": "203.0.113.7",
      "userAgent": "Mozilla/5.0 ..."
    }
  ]
}
```

`DELETE` 结束一个会话并返回 `{ "revoked": 1 }`，或返回 `404 session_not_found`。`POST /revoke-others` 结束除调用方自己之外的所有会话，并返回 `{ "revoked": <count> }`。两者还会通知每个被结束会话的依赖方（后端通道和前端通道注销），并撤销绑定到该会话的授权，因此该设备上持有的刷新令牌将不再可用。注册了注册表时，登录界面中的账户页面会显示这个列表。

`POST /revoke-others` 还会结束通过[设备流程](#device-authorization-rfc-8628)从此浏览器批准的设备。这样的设备带有此浏览器的 `sid`，其刷新授权在每次轮换中都记录着自己来自设备流程；这些授权连同据此签发的访问令牌一并撤销。当前会话中未记录签发方式的刷新授权（由早期版本写入）也会结束，因为它可能属于某个设备：升级前从此浏览器登录的依赖方需要重新登录。当前会话不会发送后端通道注销；已批准但尚未领到令牌的设备仍会领到令牌。

授权（grant）按其携带的 `sid` 匹配。无法得知 `sid` 的会话（由早期版本写入且本节点无法读取其票据的条目，或没有 `sid` 声明的登录）的授权会保留。如果自定义注册表的 `SessionId` 不是该 `sid`，请设置 `SessionDescriptor.GrantSessionId`。本库没有结束单个会话的管理路由：通过 `IUserSessionRegistry.RevokeAsync` 结束会话的宿主，应使用该值调用 `GrantRevocation.RevokeSessionGrantsAsync` 删除其授权。

### SSO 检查 {#sso-check}

```
GET /api/auth/sso-check?email=user@acme.com
```

检查该邮箱域名是否要求 SSO：

```json
{
  "ssoRequired": true,
  "providerType": "saml",
  "connectionId": "acme-azure",
  "redirectUrl": "/saml/acme-azure/login"
}
```

如果不要求 SSO：

```json
{
  "ssoRequired": false
}
```

### 登录方式 {#sign-in-methods}

```
GET /api/auth/sign-in-methods?email=user@acme.com
```

与 SSO 检查一样是匿名的,并且只根据邮箱的域名读取,因此绝不会说明账户是否存在。它回答组织的[登录规则](organizations#sign-in-rules)允许这个地址使用哪些方式,这样登录应用就只显示这些方式,并附上一条说明组织限制了成员登录方式的提示:

```json
{
  "restricted": true,
  "methods": [
    { "id": "acme-entra", "type": "oidc", "name": "Acme Entra" },
    { "id": "passkey", "type": "passkey", "name": "Passkey" }
  ]
}
```

`type` 是 `password`、`passkey`、`oidc` 或 `saml`;`id` 是 `password`、`passkey` 或连接的 id,`name` 是连接的显示名称。关于规则不会返回其他任何内容:没有租户 id,没有固定值,也没有组织。没有规则的地址、格式错误的地址和缺失的地址都回答 `{ "restricted": false, "methods": [] }`,登录应用像以前一样显示所有方式。这个查询只是给登录界面的提示。执行并不依赖它,因为每个入口都会自己询问规则。

### 登录规则的拒绝 {#sign-in-rule-refusals}

当组织的[登录规则](organizations#sign-in-rules)拒绝一次登录时,密码登录、无密码登录的完成、注册、忘记密码和重置密码都以 `403` 作答:

```json
{
  "error": "sign_in_method_not_allowed",
  "error_description": "Your organization requires you to sign in with Acme Entra, a passkey or your email and password.",
  "allowedMethods": [
    { "id": "acme-entra", "type": "oidc", "name": "Acme Entra" },
    { "id": "passkey", "type": "passkey", "name": "Passkey" },
    { "id": "password", "type": "password", "name": "Email and password" }
  ]
}
```

| `error` | 含义 |
|---|---|
| `sign_in_method_not_allowed` | 该方式不在规则允许的方式之中。`error_description` 列出允许的方式。 |
| `sign_in_account_not_managed` | 该连接是允许的,但它的令牌并非来自组织固定的 Entra 租户(`tid`)或托管域名(`hd`),或不带该声明。`error_description` 指明应改用的账户。 |

`allowedMethods` 以上面查询的形式列出规则允许的内容:先是连接,然后是通行密钥,然后是密码。`error_description` 是英文的;登录界面应显示它自己对 `error` 的翻译。

OIDC 回调和 SAML ACS 通过重定向拒绝（发生在创建任何用户之前），重定向到本次登录自身的返回地址。在普通流程中，该地址是 `/connect/authorize`，它只向登录应用发送 `?error=<code>`，不带描述，因此自建的登录界面应针对该代码显示自己的句子。用 `idp_hint` 发起的登录，或在任何人登录之前就被路由到某个组织的连接的登录，则改为在应用的 `redirect_uri` 上把错误返回给应用。

账户已有的公司登录如果不能证明其[已变更的地址](scim#a-change-of-address)，会以同样的方式返回，带 `error=address_changed`：以 `?error=address_changed` 返回登录应用，或在应用的 `redirect_uri` 上返回给应用，并附带 `error_description`。如果密码重置[无法让人进入](scim#how-the-person-gets-back-in)，两处的代码都是 `address_changed_contact_admin`。

已有的会话会依据规则再次检查。在 `/connect/authorize` 处,方式已不再被允许的会话会被登出并送去登录(`prompt=none` 时为 `login_required`),刷新则以 `invalid_grant` 被拒绝但保留授权,因此规则再次允许该会话的方式时,会话就回来了。`POST /api/v1/token` 签发的令牌获得豁免。见[会话会被再次检查](organizations#a-session-is-checked-again)。

### 密码策略 {#password-policy}

```
GET /api/auth/password-policy
```

返回服务器的密码要求（通过设置中的 `PasswordPolicy` 配置）：

```json
{
  "rules": [
    { "rule": "minLength", "value": 8, "label": "At least 8 characters" },
    { "rule": "uppercase", "value": null, "label": "Uppercase letter" },
    { "rule": "lowercase", "value": null, "label": "Lowercase letter" },
    { "rule": "digit", "value": null, "label": "Number" },
    { "rule": "specialChar", "value": null, "label": "Special character" }
  ]
}
```

默认登录界面会在重置密码页面上请求此端点，以动态显示密码要求。

## 默认密码要求 {#default-password-requirements}

在默认配置下，密码必须满足以下全部要求：

- 至少 8 个字符
- 至少一个大写字母
- 至少一个小写字母
- 至少一个数字
- 至少一个非字母数字字符
- 至少 2 个不同的字符

这些要求可以通过 `PasswordPolicy` 配置节进行自定义，参见[配置](configuration)。

## MFA 端点 {#mfa-endpoints}

### MFA 验证 {#mfa-verify}

```
POST /api/auth/mfa/verify
Content-Type: application/json

{
  "challengeId": "a1b2c3...",
  "method": "totp",
  "code": "123456"
}
```

验证一个 MFA 质询。成功时设置身份验证 Cookie 并返回用户信息。如果该质询来自一个被标记为需要修改密码的用户的密码登录，则正确的验证码得到的是 `403 password_change_required` 和一个 `resetToken`（质询被消耗，不会设置 Cookie；参见[登录](#login)）。在登录第一步之后被停用的账户，会在任何验证码被检查或使用之前返回 `403 account_disabled`。

**方法：**

| `method` | 必填字段 | 说明 |
|---|---|---|
| `totp` | `code`（6 位数字） | 来自身份验证器应用的基于时间的一次性密码 |
| `webauthn` | `assertion`（JSON 字符串） | 来自 `navigator.credentials.get()` 的 WebAuthn 断言响应 |
| `recovery` | `code`（`XXXX-XXXX`） | 一次性恢复码（使用后即被消耗） |

**重试语义：**错误的验证码**不会**作废质询，系统会先校验验证码，只在成功时才消耗质询，因此用户输错数字后可以用同一个 `challengeId` 重试（`401 invalid_code` / `assertion_failed`）。每个质询最多容忍 **5 次失败尝试**；第 5 次失败会消耗该质询并返回 `401 too_many_attempts`，强制重新登录（这将 TOTP 暴力破解限制为每个质询 5 次猜测）。质询还会过期（默认 5 分钟，`Auth:MfaChallengeExpiryMinutes`）；已过期、未知或已被消耗的 `challengeId` 会返回 `invalid_challenge`。TOTP 验证码另外还有防重放保护，来自已使用时间步长的验证码会被拒绝。

错误的因素与错误的密码计入同一个账户锁定（`Auth:MaxFailedAttempts`），已锁定的账户在此会以 `423 locked_out` 被拒绝。对于带有第二因素的账户，密码步骤不改变该计数；计数在登录完成时清零。

### 更改因素 {#changing-factors}

当账户上有处于启用状态的第二因素时，`totp/setup`、`totp/confirm`、`webauthn/setup`、`webauthn/confirm`、`recovery/generate` 和 `DELETE credentials/{credentialId}` 需要一个已完成多因素认证的会话，否则返回 `403`：

```json
{ "error": "mfa_required", "message": "Sign in again with your second factor to change your sign-in methods." }
```

第一个因素可以从仅用密码登录的会话中注册。安全戳会在因素生效之前轮换，因此其他会话结束，当前会话会重新签发。对于在更早的安全戳下签发的会话，这些端点返回 `401`。对于在更早的安全戳下签发的设置令牌，当账户没有启用中的第二因素时返回 `401`，一旦有了则返回 `403` `mfa_required`。对于在更早的安全戳下签发的质询，`/api/auth/mfa/verify` 返回 `invalid_challenge`。注册之前发送的邮箱验证链接也会失效。有密码的用户通过重置密码来确认该地址；对于没有密码的账户，由管理员发送新的验证邮件（`POST /api/v1/profile/{userId}/send-verification-email`，参见[管理 API](admin-api#send-verification-email)）。

### MFA 状态 {#mfa-status}

```
GET /api/auth/mfa/status
```

返回用户已注册的 MFA 方法。需要 Cookie 身份验证或 `X-MFA-Setup-Token` 请求头。

```json
{
  "enabled": true,
  "offered": true,
  "methods": [
    { "id": "cred-id", "type": "totp", "name": "Authenticator app", "createdAt": "...", "lastUsedAt": "..." }
  ]
}
```

当每个客户端的 `MfaPolicy` 都为 `Disabled` 时，即租户关闭了 MFA，`offered` 为 `false`，这样设置界面就可以隐藏自己。恢复码条目还额外携带 `isConsumed`。

### TOTP 设置 {#totp-setup}

```
POST /api/auth/mfa/totp/setup
→ { "setupToken": "...", "qrCodeDataUri": "data:image/png;base64,...", "manualKey": "BASE32..." }

POST /api/auth/mfa/totp/confirm
{ "setupToken": "...", "code": "123456" }
→ { "success": true }
```

当该确认是一个被标记为需要修改密码的用户的密码登录的最后一步时（使用设置令牌完成），注册会保留，设置令牌随即作废，响应为 `403 password_change_required` 和一个 `resetToken`（参见[登录](#login)）。下面的 WebAuthn 确认也是如此。

使用设置令牌时，确认即完成一次登录，因此被锁定的账户会以 `423 locked_out` 被拒绝，与 `/api/auth/mfa/verify` 的拒绝方式相同。下面的 WebAuthn 确认也适用这一点。

确认第一个因素还会为账户开启多因素认证。如果因账户一直在变化而无法写入这一项，该因素会再次被移除，返回 `409 concurrent_update`：没有注册任何内容。请在同一会话中，或使用同一个设置令牌重新开始设置，该令牌仍在原定时间过期；如果在此期间账户的会话已被他人结束，请重新登录。下面的 WebAuthn 确认也适用这一点。

### WebAuthn / 通行密钥设置 {#webauthn--passkey-setup}

```
POST /api/auth/mfa/webauthn/setup
→ { "setupToken": "...", "options": { /* PublicKeyCredentialCreationOptions */ } }

POST /api/auth/mfa/webauthn/confirm
{ "setupToken": "...", "attestationResponse": "..." }
→ { "success": true, "credentialId": "..." }
```

注册通行密钥要求**先有一个已确认的 TOTP 凭据**（`400 totp_required_first`）：通行密钥是叠加在可移植的基础因素之上、按设备提供的便利手段，因此账户永远不会落到只有通行密钥、被锁定在某台设备上的境地。邮箱域名被路由到 SSO 的用户不能注册本地通行密钥（`400 sso_managed`），否则会绕过租户的 IdP。已注册到**任何**账户（包括正在注册的用户自己的账户）的凭据 ID 会被拒绝，返回 `409 credential_already_registered`，因为重复注册会重置该凭据的签名计数器，并让两行共享同一个查找条目。

### 恢复码 {#recovery-codes}

```
POST /api/auth/mfa/recovery/generate
→ { "codes": ["ABCD-1234", "EFGH-5678", ...] }
```

生成 10 个一次性恢复码。要求至少已注册一种主要方法（TOTP 或 WebAuthn）。重新生成会替换所有现有的恢复码。

### 移除 MFA 凭据 {#remove-mfa-credential}

```
DELETE /api/auth/mfa/credentials/{credentialId}
→ { "success": true }
```

移除一个指定的 MFA 凭据。如果移除的是最后一种主要方法，则该用户的 MFA 会被禁用。需要真实的 Cookie 会话，设置令牌会被拒绝并返回 `403 session_required`（设置令牌的存在只是为了添加第一个因素，绝不能用于降低 MFA）。

### 无密码通行密钥登录 {#passwordless-passkey-login}

```
POST /api/auth/mfa/passwordless/begin
→ { "challengeId": "...", "options": { /* PublicKeyCredentialRequestOptions */ } }

POST /api/auth/mfa/passwordless/complete
{ "challengeId": "...", "assertion": "..." }
→ { "userId": "...", "email": "...", "name": "..." }
```

无需任何预先用户上下文的可发现凭据（常驻通行密钥）登录：`begin` 签发一个 `allowCredentials` 列表为空的断言质询，`complete` 则**根据**所选的通行密钥解析出用户，验证断言并让其登录（会话带有 MFA 标记，因为通行密钥是抗网络钓鱼的强身份验证）。由于在该流程之前没有识别出任何用户，WebAuthn §7.2 第 6 步规定此处身份验证器的用户句柄是必需的：不带用户句柄的断言会被拒绝并返回 `401 user_handle_required`，而用户句柄指向凭据所有者以外账户的断言会被拒绝并返回 `401 credential_not_found`。如果解析出的用户的邮箱域名被路由到 SSO，登录会被拒绝并返回 `409 sso_required` + `redirectUrl`，使本地通行密钥无法绕开强制使用的 IdP。

如果用户所在组织的[登录规则](organizations#sign-in-rules)排除了通行密钥,`complete` 会在 `sso_required` 检查之后,以[登录规则的拒绝](#sign-in-rule-refusals)中的 `403` 被拒绝。通行密钥登录计为 `passkey`。

在目录做出的[地址变更](scim#a-change-of-address)尚未得到证明期间，通过了这些检查的通行密钥会得到 `403 address_changed`；如果[登录规则](organizations#sign-in-rules)不允许使用密码，则得到 `403 address_changed_contact_admin`。

## 设备授权（RFC 8628） {#device-authorization-rfc-8628}

### 请求设备代码 {#request-device-code}

```
POST /connect/deviceauthorization
Content-Type: application/x-www-form-urlencoded

client_id=my-cli&scope=openid+profile
```

返回设备代码、用户代码和验证 URI：

```json
{
  "device_code": "abc123...",
  "user_code": "ABCD-EFGH",
  "verification_uri": "https://auth.example.com/device",
  "verification_uri_complete": "https://auth.example.com/device?user_code=ABCD-EFGH",
  "expires_in": 300,
  "interval": 5
}
```

当客户端指定了[品牌配置集](branding#branding-sets)时，`verification_uri_complete` 末尾还会带有 `&client_id=...`，以便登录页面使用该配置集。`GET /device` 将 `user_code` 和 `client_id` 传递给登录应用的 `/device` 页面。`verification_uri` 从不携带客户端。

`expires_in` 来自客户端的 `DeviceCodeLifetimeSeconds`（默认 300）。设备向用户显示 `verification_uri` 和 `user_code`，然后使用 `device_code` 轮询令牌端点，间隔不得短于 `interval` 秒，否则令牌端点会返回 `slow_down`（RFC 8628 §3.5）。在用户尚未批准时，令牌端点返回 `authorization_pending`。用户访问验证 URI、登录，并输入用户代码以批准。

### 批准前显示请求内容 {#show-the-request-before-approving}

```
GET /api/auth/device/info?user_code=ABCD-EFGH
```

需要 Cookie 身份验证。描述该代码将授予的内容，以便批准界面在用户批准之前向其显示是哪个应用在请求（由攻击者发起、并在一个不透明的提示上被批准的设备流程，正是 RFC 8628 §5.4 所警告的非法同意模式）：

```json
{
  "clientId": "my-cli",
  "clientName": "My CLI",
  "clientUri": "https://example.com",
  "logoUri": null,
  "scopes": ["openid", "profile"]
}
```

`scopes` 是实际将被授予的内容，即在对受角色限制的作用域应用按用户的角色检查之后的结果，而不是原始请求。错误：`401 not_authenticated`、`400 user_code_required`、`400 invalid_user_code`（未知、已被消耗或已过期）、`400 expired`。它与批准操作共享同一个限流桶（见下文）。

### 批准设备 {#approve-device}

```
POST /api/auth/device/approve
Content-Type: application/x-www-form-urlencoded

user_code=ABCD-EFGH&scopes=openid+profile
```

需要 Cookie 身份验证和同源请求。`scopes` 是可选的（以空格分隔）：它只能收窄用户有权获得的范围，绝不能扩大；省略时授予全部有权获得的范围。为当前用户批准该设备代码，并返回 `200 { "approved": true }`。之后设备即可通过令牌端点，使用授权类型 `urn:ietf:params:oauth:grant-type:device_code` 将设备代码兑换为令牌。

提交的代码在查找之前会按 RFC 8628 §6.1 进行规范化：转换为大写，并丢弃 31 个字符的代码字母表之外的每一个字符。`ABCD-EFGH`、`abcd-efgh`、`ABCDEFGH`、`ABCD EFGH`，以及复制粘贴时把连字符变成了长破折号的写法，都是同一个代码。连字符的存在只是为了让代码更便于朗读。

| 状态 | `error` | 含义 |
|---|---|---|
| 400 | `user_code_required`, `invalid_user_code`, `expired` | 与 `info` 相同 |
| 401 | `not_authenticated` | 自此会话登录以来，账户的安全戳已发生变化，或者用户已被停用或删除。该会话会被注销 |
| 400 | `invalid_scope` | 提供了 `scopes`，但其中没有任何一个是用户有权获得的作用域 |
| 403 | `access_denied` | 用户对所请求的作用域均无权获得（`Scope.AllowedRoles`） |
| 403 | `mfa_enrolment_required` | 客户端实际生效的 MFA 策略为 `Required`，而用户没有第二因素；请先注册，然后再次批准 |

输入操作按每个主体每分钟十次尝试进行限流（RFC 8628 §5.1），由 `info`、`approve` 和 `deny` 共享；第十一次返回 `429`。在默认的进程内限流器下，该计数器是按节点计算的，因此多副本部署还应在边缘层实施该限制。

### 拒绝设备 {#deny-device}

```
POST /api/auth/device/deny
Content-Type: application/x-www-form-urlencoded

user_code=ABCD-EFGH
```

需要 Cookie 身份验证和同源请求。记录用户的拒绝并返回 `200 { "success": true }`。在代码过期之前，设备对令牌端点的下一次轮询会得到 `access_denied`（RFC 8628 §3.5），而不是 `authorization_pending`。错误和限流桶与 `info` 相同。

## 令牌内省（RFC 7662） {#token-introspection-rfc-7662}

```
POST /connect/introspect
Content-Type: application/x-www-form-urlencoded
Authorization: Basic base64(client_id:client_secret)

token=eyJhbGci...
```

或使用表单编码的凭据：

```
POST /connect/introspect
Content-Type: application/x-www-form-urlencoded

token=eyJhbGci...&client_id=my-app&client_secret=secret
```

返回令牌元数据：

```json
{
  "active": true,
  "sub": "user-id",
  "client_id": "my-app",
  "scope": "openid profile",
  "iss": "https://auth.example.com",
  "exp": 1234567890,
  "iat": 1234567890,
  "token_type": "Bearer"
}
```

非活动或无效的令牌返回 `{ "active": false }`。同时支持 JWT 访问令牌和不透明的刷新令牌。

如果目录给该令牌的账户设置了另一个邮箱地址，在新地址得到证明之前返回 `{ "active": false }`，证明之后，对证明之前的令牌仍然如此（参见[地址变更](scim#a-change-of-address)）。

尚未读取到任何签名密钥的服务器无法判断 JWT，会返回 `503` `temporarily_unavailable` 并附带 `Retry-After: 30`，而不是 `{ "active": false }`；不需要密钥的刷新令牌仍可内省。

在判断令牌期间如果某个存储无法读取，请求会以 `500` `server_error` 失败，这样 `{ "active": false }` 永远不会成为一个无人能够检查的令牌的答案。请再次查询。

## 同意端点 {#consent-endpoints}

### 同意信息 {#consent-info}

```
GET /consent/info?client_id=my-app
```

需要 Cookie 身份验证。返回同意页面所需的客户端详情和所请求的作用域。这些作用域并不取自查询字符串：它们是授权端点为该用户和客户端记录下的提议（经过角色权限过滤之后），因此精心构造的链接无法把一个受信任客户端的名称放在由调用方任意选择的权限列表之上。

```json
{
  "clientId": "my-app",
  "clientName": "My Application",
  "description": null,
  "clientUri": null,
  "logoUri": null,
  "scopes": ["openid", "profile", "email"],
  "scopeDetails": [
    { "name": "openid", "displayName": null, "description": null, "emphasize": false, "required": false, "group": null },
    { "name": "profile", "displayName": null, "description": null, "emphasize": false, "required": false, "group": null },
    { "name": "email", "displayName": null, "description": null, "emphasize": false, "required": false, "group": null }
  ]
}
```

`scopeDetails` 与 `scopes` 平行（顺序相同，每个作用域一个条目），因此只读取 `scopes` 的登录应用仍可正常工作。每个条目携带为该作用域注册的展示信息：

| 字段 | 含义 |
|---|---|
| `name` | 作用域名称，与 `scopes` 中的相同。 |
| `displayName` | 已注册的显示名称；作用域未注册时为 `null`。 |
| `description` | 已注册的描述，或 `null`。 |
| `emphasize` | 当该作用域被注册为影响重大时为 `true`，界面可以突出显示它。默认为 `false`。 |
| `required` | 当该作用域被注册为不可拒绝时为 `true`：界面将其显示为已勾选并锁定。默认为 `false`。 |
| `group` | 该作用域归入的标题，或 `null` 表示单独显示。 |

未注册的作用域会在 `displayName`、`description` 和 `group` 上得到 `null`，在两个标志上得到 `false`，登录应用则会退回使用自己的措辞。注册措辞的方法参见[作用域](scopes)。

错误：

| 状态 | 正文 | 时机 |
|---|---|---|
| `401` | 无 | 没有已登录的用户。 |
| `404` | `{ "error": "client_not_found" }` | 未知的 `client_id`。 |
| `400` | `{ "error": "no_pending_consent_request" }` | 该用户和客户端没有有效的同意提议（从未记录，或已过期）。 |

### 提交同意 {#submit-consent}

```
POST /consent
Content-Type: application/json

{
  "clientId": "my-app",
  "decision": "allow",
  "scopes": ["openid", "profile", "email"],
  "returnUrl": "/connect/authorize?..."
}
```

记录用户的同意决定（需要 Cookie 身份验证），并返回 `{ "redirect": "..." }` 供 SPA 跳转。允许时，被授予的作用域会被持久化（会按客户端的 `AllowedScopes` 过滤，因此被篡改的正文无法记录该客户端本无法请求的作用域），重定向会指回授权流程。在 `"decision": "deny"` 时，重定向指向客户端的 `redirect_uri`，并带有 `access_denied` 错误。经推送的请求（`request_uri`）以同样的方式应答，使用推送时的 `redirect_uri` 和 `state`。页面可以原样跟随这个应答：服务器放入其中的只有客户端已注册的 `redirect_uri` 或 `/`。自定义的同意页面不应像 `resolveRedirect` 那样将它限制为各应用的主页 URL，因为这类客户端不一定有主页 URL，并且可能使用环回地址或自定义协议；只需拒绝可运行脚本的协议（`javascript:`、`data:`、`vbscript:`、`blob:`）。

账户安全戳已变化的会话，或其用户已被停用或删除的会话，不会记录任何内容：它会被注销，并得到 `401`。

### 列出授权 {#list-grants}

```
GET /consent/grants
```

返回用户已授权的所有应用：

```json
[
  {
    "clientId": "my-app",
    "clientName": "My Application",
    "scopes": ["openid", "profile", "email"],
    "consentedAt": "2026-04-09T12:00:00Z"
  }
]
```

### 撤销授权 {#revoke-grant}

```
DELETE /consent/grants/{clientId}
```

撤销对某个特定应用的同意。用户在下次登录时会被提示重新同意。

## 发现文档与签名密钥（JWKS） {#discovery-and-signing-keys-jwks}

两者都是公开且匿名的。资源服务器正是使用它们来验证本服务器签发的令牌。

```
GET /.well-known/openid-configuration
GET /.well-known/oauth-authorization-server
GET /.well-known/openid-configuration/jwks
```

- 两个元数据路径返回相同的发现文档；其 `jwks_uri` 为 `{issuer}/.well-known/openid-configuration/jwks`。
- JWKS 列出每一个未过期的签名密钥（`kty`、`use`、`kid`、`alg`，以及 EC 密钥的 `crv`/`x`/`y`）。轮换会提前数天发布下一个密钥，因此缓存的副本永远不会缺少签名某个令牌所用的密钥。
- 响应携带 `Cache-Control: public, max-age=3600`。
- 签名仅使用 ES256；发现文档声明 `id_token_signing_alg_values_supported: ["ES256"]`。
- 签发者来自 `ITenantContext`，密钥来自 `IKeyManager`，因此使用按租户密钥管理器的多租户宿主会提供按租户的密钥。
- 尚未读取到任何签名密钥的节点对 JWKS 请求返回 `503` `temporarily_unavailable` 并附带 `Retry-After: 30`，而不是空的密钥集合。

## 授权端点行为 {#authorization-endpoint-behaviour}

`GET /connect/authorize` 是授权码流程的入口。对于任何基于它构建客户端或登录界面的人来说，有两项行为很重要。

### 响应中的签发者（RFC 9207） {#issuer-in-the-response-rfc-9207}

每一次重定向回客户端 `redirect_uri` 的响应都携带一个保存签发者的 `iss` 查询参数，成功时（与 `code` 和 `state` 一起）和出错时（与 `error`、`error_description` 和 `state` 一起）都是如此。用户在 `/consent` 拒绝同意时的错误重定向也同样适用。发现文档通过 `authorization_response_iss_parameter_supported: true` 声明这一点。与多个授权服务器通信的客户端应将 `iss` 与其发起流程时所针对的签发者进行比较，这正是抵御混淆攻击的方法；忽略该参数的客户端不受影响。在得知可信的 `redirect_uri` 之前产生的错误（未知的 `client_id`、未注册的重定向 URI）会以 JSON 错误正文而不是重定向的形式返回，因此这些错误上没有 `iss`。

### `prompt` 与 `max_age` {#prompt-and-max_age}

| 请求 | 行为 |
|---|---|
| `prompt=login` | 现有会话被注销，用户被引导到 `/login` 重新进行身份验证。`login` 值会从 `returnUrl` 中移除，使新的登录不会陷入被反复强制重新验证的循环；`consent` 会保留，并在登录之后询问。对于[推送的请求](par)，prompt 随存储的载荷一起传递，而循环的打破方式是要求会话的 `auth_time` 不早于该请求被推送的时刻（对于通过身份提供方进行的登录，则是该登录在此处完成的时刻） |
| `prompt=select_account` | 按 `prompt=login` 处理：服务器每个浏览器只保留一个会话，因此选择账户就是登录界面 |
| `prompt=create` | 未通过身份验证的用户被引导到 `/login/register`，而不是登录表单。已有会话则直接继续 |
| `prompt=consent` | 即使已存储的授权足以满足请求，也会显示同意界面，每个请求一次（已满足标记只能使用一次） |
| `prompt=none` | 永远不显示任何界面。服务器以重定向作答，携带 `login_required`（没有会话）、`interaction_required`（需要 MFA 升级验证或注册）或 `consent_required`（需要同意） |
| `max_age=N` | 如果会话的 `auth_time` 早于 `N` 秒之前、不存在，或让该会话登录的身份提供方[未声明时间](#a-provider-that-does-not-say-when-it-authenticated-the-user)，则用户会像 `prompt=login` 一样被重新验证身份。`max_age=0` 始终重新验证。当用户被引导去登录时，`max_age` 会从 `returnUrl` 中移除，使随后的登录不会被要求两次 |

`prompt=none` 与任何其他值组合时会以 `invalid_request` 拒绝，`none`、`login`、`consent`、`select_account` 和 `create` 之外的任何值也同样如此。可嵌入的 `Authagonal.Protocol` 宿主以相同方式处理 `prompt=login`、`select_account`、`none` 和 `max_age`，但它没有同意界面，因此对 `prompt=consent` 回应 `consent_required`。

### 通过身份提供方登录 {#sign-ins-through-an-identity-provider}

当 authorize 将用户引导到 SAML 或 OIDC 连接时，`prompt=login` 和 `max_age` 会随请求一起发送。无论是其中哪一个，SAML AuthnRequest 都带有 `ForceAuthn="true"`。发往上游的 OIDC 授权请求在有 `max_age` 时带有 `max_age=N`，在 `prompt=login` 或 `max_age=0` 时带有 `prompt=login`。没有自带 `max_age` 的 `prompt=login` 还会发送 `max_age=0`（OIDC Core 视二者等效），这样提供方就必须给出 `auth_time`。它们以 `upstream_reauth` 和 `upstream_age_limit` 的形式通过 `returnUrl` 到达联合身份端点，因此自定义登录界面必须原样传递 `returnUrl`。对于[推送的请求](par)，服务器还会自行检查所推送的要求。

会话的 `auth_time`（因而也是 ID 令牌的 `auth_time`）是提供方声明其对用户完成身份验证的时间：断言的 `AuthnInstant`，或上游 id_token 的 `auth_time`。晚于当前时间的值按当前时间读取。当请求既未要求 `prompt=login` 也未要求 `max_age`，或连接接受缺失时（[见下文](#a-provider-that-does-not-say-when-it-authenticated-the-user)），缺失的值也按当前时间读取。小数或数字字符串向下取整；当请求带有这两个参数中的任一个时，不是数字的值会以 `login_required` 被拒绝，否则按缺失读取。在此处完成第二因素不会改变它。

如果该时间对于请求来说过旧（对于 `prompt=login` 超过 5 分钟，对于 `max_age` 超过 `max_age` 加 5 分钟，这 5 分钟用于涵盖时钟差异），则不会创建会话，客户端会在其重定向 URI 上收到 `error=login_required`。

#### 未声明何时验证用户身份的提供方 {#a-provider-that-does-not-say-when-it-authenticated-the-user}

不带 `auth_time` 的上游 id_token，或不带 `AuthnInstant` 的断言，无法满足 `prompt=login` 或 `max_age`：不会建立会话，客户端收到 `error=login_required`，在提供方回调时和恢复推送请求（PAR）时都是如此。由这样的提供方登录的会话也无法满足之后的 `max_age`：用户会被引导重新登录，届时提供方必须声明时间。不带这两个参数中任何一个的请求不受影响。

- [Microsoft Entra ID](https://learn.microsoft.com/en-us/entra/identity-platform/optional-claims-reference) 只有在应用注册中将 `auth_time` 添加为可选声明时才会发送它。请添加该声明。
- [Google](https://developers.google.com/identity/openid-connect/reference) 只有在授权请求通过 `claims` 参数要求时才发送 `auth_time`，而 Authagonal 不会添加该参数；其文档中也没有 `prompt=login` 和 `max_age`。如果发送其中任一参数的客户端仍须能通过 Google 登录，请在该连接上开启 `AllowUnstatedAuthTime`。

`AllowUnstatedAuthTime` 按连接设置，适用于 OIDC 和 SAML，默认关闭。开启后，缺失的时间会被接受，`auth_time` 为登录在此处完成的时间。这并不表明提供方再次对用户进行了身份验证，因此发送 `prompt=login` 或 `max_age` 的客户端从该连接得不到这一保证。提供方声明的时间仍会照常检查。可在创建连接时设置，之后通过[管理 API](admin-api) 设置，或在预置配置中设置（其值在每次启动时写入）。在开启期间建立的会话会一直保留这一例外，直到会话结束。

两个参数都不带时，不会向提供方提出任何要求，`auth_time` 仍然是提供方报告的时间：当提供方复用了自己的会话时，它可能是数小时或数天之前的时间。服务器没有针对客户端的默认最长时效。按自身限制检查 `auth_time` 的客户端应将该限制作为 `max_age` 发送。

## 构建自定义登录界面 {#building-a-custom-login-ui}

默认 SPA（`login-app/`）是此 API 的一种实现。要构建你自己的界面：

1. 在路径 `/login`、`/forgot-password`、`/reset-password`、`/consent`、`/device` 上提供你的界面
2. 授权端点会将未通过身份验证的用户重定向到 `/login?returnUrl={encoded-authorize-url}`
3. 登录成功（Cookie 已设置）后，将用户重定向到 `returnUrl`
4. 密码重置链接使用 `{Issuer}/login/reset-password?p={token}`（登录 SPA 挂载在 `/login` 之下）；当请求来自某次登录时，其后跟有 `&returnUrl=...` 或 `&continue_client=...`（参见[忘记密码](#forgot-password)）。在返回登录和重新申请的链接上保留它
5. 在你自己的链接上保留 `returnUrl`、`continue_client` 和设备页面的 `client_id`，包括让未登录用户去登录时使用的 `returnUrl`。[品牌配置集](branding#how-a-page-finds-its-client)依靠它们确定客户端
6. 返回时，OIDC 提供方的错误会到达 `/login?error=oidc_error&error_description=...`；如果主机配置了[品牌配置集](branding#branding-sets)、这次登录带有 `returnUrl`，且返回的 `state` 与浏览器的 Cookie 匹配，也会一并附上

你的界面必须与 API 位于**同一来源**，因为：
- Cookie 身份验证使用 `SameSite=Lax` + `HttpOnly`
- 授权端点重定向到 `/login`（相对路径）
- 重置链接使用 `{Issuer}/login/reset-password`
