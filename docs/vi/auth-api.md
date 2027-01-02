---
layout: default
title: Auth API
locale: vi
---

# Auth API

Các endpoint này vận hành SPA đăng nhập. Chúng dùng xác thực bằng cookie (`SameSite=Lax`, `HttpOnly`).

Nếu bạn đang xây dựng một giao diện đăng nhập tùy chỉnh, đây là những endpoint bạn cần lập trình theo.

## Endpoint {#endpoints}

### Đăng nhập {#login}

```
POST /api/auth/login
Content-Type: application/json

{
  "email": "user@example.com",
  "password": "password123"
}
```

**Thành công (200):** Đặt một auth cookie và trả về:

```json
{
  "userId": "abc123",
  "email": "user@example.com",
  "name": "Jane Doe",
  "mfaAvailable": false
}
```

`mfaAvailable` là `true` khi `MfaPolicy` của client là `Enabled` nhưng người dùng chưa đăng ký (giao diện có thể đề nghị thiết lập); khi đó một trường `clientId` cũng được trả về kèm theo.

**Yêu cầu MFA (200):** Nếu người dùng đã đăng ký MFA, họ **luôn** bị yêu cầu xác minh, bất kể `MfaPolicy` của client đang gửi request là gì (MFA là thuộc tính của người dùng/phiên, không phải của client):

```json
{
  "mfaRequired": true,
  "challengeId": "a1b2c3...",
  "methods": ["totp", "webauthn", "recoverycode"],
  "webAuthn": { /* PublicKeyCredentialRequestOptions */ }
}
```

Client nên chuyển hướng tới một trang xác minh MFA và gọi `POST /api/auth/mfa/verify`.

**Yêu cầu thiết lập MFA (200):** Nếu `MfaPolicy` là `Required` và người dùng chưa đăng ký MFA, hoặc, dưới bất kỳ chính sách nào, nếu tài khoản đang bật MFA mà không có yếu tố nào đã được xác nhận:

```json
{
  "mfaSetupRequired": true,
  "setupToken": "abc123..."
}
```

Client nên chuyển hướng tới một trang thiết lập MFA. Setup token xác thực người dùng với các endpoint thiết lập MFA qua header `X-MFA-Setup-Token`. Một setup token không còn thay đổi được phương thức đăng nhập một khi tài khoản đã có một yếu tố: các lệnh gọi thiết lập và xác nhận khi đó trả lời `403 mfa_required`.

**Phản hồi lỗi:**

| `error` | Trạng thái | Mô tả |
|---|---|---|
| `invalid_credentials` | 401 | Sai email hoặc mật khẩu. Cố ý giống hệt nhau với email không tồn tại (chống dò tìm tài khoản). |
| `locked_out` | 423 | Quá nhiều lần thử thất bại. Có kèm `retryAfter` (giây). |
| `account_disabled` | 403 | Tài khoản đã bị vô hiệu hóa (chỉ được báo sau khi nhập đúng mật khẩu) |
| `address_changed` | 403 | Một thư mục [đã đổi địa chỉ của tài khoản](scim#a-change-of-address) và chưa ai chứng minh địa chỉ mới (chỉ được báo sau khi nhập đúng mật khẩu). `message` yêu cầu đặt lại mật khẩu |
| `email_not_confirmed` | 403 | Email chưa được xác minh (chỉ được báo sau khi nhập đúng mật khẩu) |
| `password_change_required` | 403 | Mật khẩu đúng, nhưng người dùng phải đổi nó trước khi được cấp phiên (chỉ được báo sau khi nhập đúng mật khẩu và hoàn tất mọi bước MFA). Body mang `resetToken`, một token đặt lại dùng một lần. Xem bên dưới. |
| `sso_required` | 409 | Tên miền yêu cầu SSO. `redirectUrl` trỏ tới trang đăng nhập SSO. |
| `sign_in_method_not_allowed` | 403 | Tổ chức của người dùng không cho phép đăng nhập bằng mật khẩu với email này. Phản hồi còn có `allowedMethods` (xem [Từ chối do quy tắc đăng nhập](#sign-in-rule-refusals)). Được kiểm tra trước mật khẩu, nên mật khẩu sai cũng nhận mã này. |
| `captcha_failed` | 400 | Xác minh Turnstile thất bại (chỉ khi Turnstile được cấu hình; khi đó request cần có trường `turnstileToken`) |
| `email_required` | 400 | Trường email trống |
| `password_required` | 400 | Trường mật khẩu trống |

**Yêu cầu đổi mật khẩu (403):** Một người dùng bị gắn cờ phải đổi mật khẩu (người dùng được di chuyển từ nguồn Duende có cờ `ChangePassword` được đặt, xem [Di chuyển dữ liệu](migration)) sẽ không được cấp phiên khi đăng nhập bằng mật khẩu. Sau khi đã qua mật khẩu và mọi bước MFA mà người dùng có hoặc phải đăng ký, câu trả lời là:

```json
{
  "error": "password_change_required",
  "resetToken": "base64url-token"
}
```

`resetToken` được tạo giống cách tạo token trong email quên mật khẩu: hãy dùng nó tại `POST /api/auth/reset-password` làm `token`. Giao diện đăng nhập mặc định đưa người dùng tới `/reset-password?p={resetToken}&reason=password_change_required`, nơi trang đặt lại nói rõ vì sao họ ở đó. Đặt lại thành công sẽ đặt mật khẩu mới và xóa yêu cầu; lần đăng nhập kế tiếp là một lần đăng nhập bình thường. Cùng câu trả lời này cũng đến từ `POST /api/auth/mfa/verify` (xem bên dưới) và từ các bước xác nhận thiết lập TOTP và WebAuthn khi chúng kết thúc một lần đăng nhập bằng mật khẩu. Đăng nhập SAML, OIDC và passkey không bị chặn.

### Đăng ký {#register}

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

Tạo một tài khoản người dùng mới và gửi email xác minh. Trả về `201 { "success": true, "userId": "..." }`. Các trường tùy chọn: `locale` (thẻ BCP-47 được lưu trên người dùng) và `customAttributes` (một map chuỗi).

Việc đăng ký cố ý được thiết kế **trung lập trước việc dò tìm tài khoản**: nếu email đã được đăng ký, phản hồi vẫn là cùng một `201` trung lập (kèm một `userId` dùng một lần rồi bỏ) và chủ sở hữu thật sẽ nhận một email thông báo đăng nhập/đặt lại mật khẩu thay vào đó. Việc đăng ký cũng bị giới hạn tần suất theo IP, trả `429 rate_limited` khi vượt quá (cửa sổ thời gian và mức trần có thể cấu hình qua `Auth:MaxRegistrationsPerIp` / `Auth:RegistrationWindowMinutes`).

Một địa chỉ email thuộc [quy tắc đăng nhập](organizations#sign-in-rules) của một tổ chức hoặc `registrationDomains` của một kết nối được trả lời trước khi tạo bất cứ thứ gì: `409 sso_required` với một `redirectUrl` mang địa chỉ dưới dạng `loginHint` khi quy tắc loại mật khẩu và cho phép đúng một phương thức bên ngoài, hoặc khi không quy tắc nào áp dụng cho địa chỉ và một kết nối sở hữu miền của nó, và `403` ở [Từ chối do quy tắc đăng nhập](#sign-in-rule-refusals) khi quy tắc loại mật khẩu và không cho phép phương thức bên ngoài nào hoặc cho phép nhiều phương thức. Nó chỉ phụ thuộc vào miền của địa chỉ, nên không tiết lộ gì về việc tài khoản có tồn tại hay không.

### Xác nhận email {#confirm-email}

```
GET  /api/auth/confirm-email?token={token}
POST /api/auth/confirm-email?token={token}
```

Xác nhận địa chỉ email của người dùng bằng token trong email xác minh. `GET` là liên kết bấm được trong email: nó hiển thị một trang một-cú-bấm và không thay đổi gì. Nút trên trang gửi token bằng `POST`, và trình duyệt được chuyển hướng tới `/login?email_confirmed=1`. Chương trình gọi `POST` nhận JSON (token cũng có thể được gửi trong body JSON dưới dạng `{ "token": "..." }`); phản hồi có thể kèm một `appLink` tùy chọn (đích "tiếp tục tới ứng dụng"). Một lần xác nhận hoàn tất việc [nhận lại một tài khoản không mật khẩu](user-upgrade) thay vào đó dẫn tới việc chọn mật khẩu: trình duyệt được chuyển hướng tới `/login/reset-password?p={token}`, và phản hồi JSON mang địa chỉ đầy đủ của trang đó trong `setPasswordUrl` (`null` trong các trường hợp khác). Với tài khoản đã được xác nhận, bấm nút không làm liên kết mất hiệu lực, trừ khi lần bấm đó hoàn tất việc nhận lại một tài khoản không mật khẩu: cho đến khi liên kết hết hạn, địa chỉ của tài khoản thay đổi, hoặc điều gì khác làm thay đổi security stamp của tài khoản (chẳng hạn đặt lại mật khẩu), bấm lại sẽ chấp nhận lời mời đang mở vào lúc đó.

Khi việc đăng ký bắt nguồn từ một lần đăng nhập, mọi địa chỉ `/login` mà trình duyệt được dẫn tới đều giữ lần đăng nhập đó: `continue_client` nêu client và `returnUrl` chứa request cần quay lại, mỗi tham số có mặt khi lần đăng ký có giá trị đó. `returnUrl` dài hơn 2048 ký tự sẽ bị bỏ qua. Điều này áp dụng cho chuyển hướng thành công, các chuyển hướng `error=` và liên kết đăng nhập trên các phản hồi đã hết hạn và đã xác nhận của trang một-cú-bấm.

### Provider {#providers}

```
GET /api/auth/providers
```

Trả về danh sách các identity provider bên ngoài đã được cấu hình (để hiển thị các nút SSO):

```json
{
  "providers": [
    { "connectionId": "google", "name": "Google", "type": "oidc", "iconUrl": null, "loginUrl": "/oidc/google/login" }
  ],
  "turnstileSiteKey": null
}
```

Các kết nối có cấu hình `AllowedDomains` bị **loại trừ**: chúng được truy cập theo kiểu nhập email trước qua `/api/auth/sso-check` thay vì qua một nút. `turnstileSiteKey` được đặt khi Cloudflare Turnstile được cấu hình (khi đó giao diện đăng nhập phải gửi `turnstileToken` cùng các request đăng nhập/đăng ký/mật khẩu).

### Đăng xuất {#logout}

```
POST /api/auth/logout
```

Kết thúc phiên của bên gọi theo cùng cách `/connect/endsession` làm: logout token back-channel được gửi tới các relying party có URI đã đăng ký, các grant được phát hành cho phiên đó bị thu hồi, và auth cookie bị xóa. Yêu cầu xác thực bằng cookie và một request cùng origin. Trả về `200`:

```json
{
  "success": true,
  "frontchannel_logout_uris": ["https://myapp.example.com/oidc/frontchannel"]
}
```

`frontchannel_logout_uris` liệt kê các URL đăng xuất front-channel mà bên gọi nên tải (trong iframe ẩn) để hoàn tất việc đăng xuất trong trình duyệt; danh sách rỗng khi không có client nào đăng ký URL như vậy. Xem [Đăng xuất front-channel](front-channel-logout).

Với phiên phía máy chủ, nếu không đọc được phiên (lỗi kho lưu trữ hoặc lỗi bộ mã hóa dữ liệu lưu trữ) thì không có gì bị đăng xuất: câu trả lời là `503 temporarily_unavailable` kèm `Retry-After: 30`, và cookie được giữ lại. `/connect/endsession` và các endpoint đăng xuất SAML trả lời theo cùng cách.

### Quên mật khẩu {#forgot-password}

```
POST /api/auth/forgot-password
Content-Type: application/json

{
  "email": "user@example.com"
}
```

Trả về `200` dù tài khoản có tồn tại hay không (chống dò tìm tài khoản), trừ khi request bị từ chối: quá nhiều request từ một địa chỉ (`429`), không vượt qua kiểm tra bot ở nơi có cấu hình kiểm tra đó (`400`), hoặc quy tắc đăng nhập bên dưới (`403`). Không trường hợp nào trong số này phụ thuộc vào tài khoản. Nếu người dùng tồn tại và có mật khẩu, hoặc một thư mục [đã đổi địa chỉ của tài khoản](scim#a-change-of-address) và chưa ai chứng minh địa chỉ đó, hoặc một [việc nhận lại tài khoản không mật khẩu](user-upgrade) đã được xác nhận mà chưa chọn mật khẩu, một email đặt lại mật khẩu sẽ được gửi. Tài khoản như vậy không được gửi gì khi việc đặt lại mật khẩu [không phải là đường vào](scim#how-the-person-gets-back-in).

Tham số query tùy chọn `returnUrl` (`POST /api/auth/forgot-password?returnUrl=...`) là lần đăng nhập mà người dùng đang rời đi. Giao diện đăng nhập mặc định gửi tham số này. Liên kết đặt lại mang nó theo:

| `returnUrl` được gửi | Liên kết đặt lại thêm |
|---|---|
| Một đường dẫn trên máy chủ này, hoặc URL tuyệt đối thuộc origin của issuer, tối đa 2048 ký tự, không có `request_uri` (request được đẩy lên hết hạn sau vài phút) | `&returnUrl=...` |
| Giá trị khác bất kỳ có nêu `client_id` | `&continue_client=...` |
| Giá trị khác nữa, hoặc không có | Không thêm gì |

Nếu [quy tắc đăng nhập](organizations#sign-in-rules) của tổ chức chứa địa chỉ loại mật khẩu, yêu cầu bị từ chối với `403` ở [Từ chối do quy tắc đăng nhập](#sign-in-rule-refusals), và không có email nào được gửi. Lời từ chối dựa trên miền, nên vẫn không tiết lộ gì về việc tài khoản có tồn tại hay không.

### Đặt lại mật khẩu {#reset-password}

```
POST /api/auth/reset-password
Content-Type: application/json

{
  "token": "base64-encoded-token",
  "newPassword": "NewSecurePass1!"
}
```

| `error` | Mô tả |
|---|---|
| `weak_password` | Không đáp ứng yêu cầu về độ mạnh |
| `invalid_token` | Token sai định dạng. Hoặc token không còn hiệu lực. Trường hợp này gồm tài khoản đã bị vô hiệu hóa, và tài khoản mà mật khẩu, địa chỉ hoặc yếu tố thứ hai bị người khác thay đổi trong lúc đang đặt lại: thay đổi của họ được giữ nguyên và cần một liên kết mới. Liên kết được mở khi tài khoản đã bị vô hiệu hóa thì không bị dùng mất: nó vẫn dùng được nếu tài khoản được kích hoạt lại trong thời hạn của liên kết. |
| `token_expired` | Token đã hết hạn (mặc định có hiệu lực 60 phút, có thể cấu hình qua `Auth:PasswordResetExpiryMinutes`) |
| `concurrent_update` | Tài khoản thay đổi liên tục trong khi mật khẩu đang được ghi (`409`). Không có gì bị thay đổi và liên kết vẫn dùng được. |
| `sign_in_method_not_allowed` | Tổ chức của người dùng đã lưu không cho phép mật khẩu (`403`, kèm `allowedMethods`). Được kiểm tra khi dùng token, nên cũng bao phủ liên kết gửi trước quy tắc, và token không bị tiêu hao. |
| `address_changed_contact_admin` | Tên miền của địa chỉ được [định tuyến đến một kết nối](scim#how-the-person-gets-back-in), và tài khoản mà [một thư mục đã đổi địa chỉ](scim#a-change-of-address) và chưa ai chứng minh vẫn còn một đăng nhập công ty, một passkey hoặc một yếu tố thứ hai (`403`). Không có gì bị gỡ và token không bị tiêu hao. Chỉ tài khoản vẫn còn một trong ba thứ này mới bị từ chối. Vì vậy liên kết của lời mời đã được gửi lại trước khi tên miền được định tuyến vẫn dùng được, vì việc gửi lại lời mời đã gỡ cả ba trước đó. |

Trên tài khoản mà [một thư mục đã đổi địa chỉ](scim#a-change-of-address) và chưa ai chứng minh, chỉ liên kết gửi đến địa chỉ mới mới dùng được; mọi token khác là `invalid_token`. Dùng liên kết đó trước tiên gỡ mật khẩu cũ, yếu tố thứ hai, passkey, các đăng nhập công ty và các phiên, rồi đặt mật khẩu và xác nhận địa chỉ.

Đặt lại thành công cũng xóa cờ `password_change_required` trên người dùng.

Liên kết được gửi qua thư, để đặt lại mật khẩu hoặc để mời, chỉ dùng được khi tài khoản vẫn giữ địa chỉ mà liên kết đã được gửi tới: khi địa chỉ đã đổi, câu trả lời là `400 invalid_token`. Liên kết do bản phát hành trước gửi không ghi nơi đã gửi tới và hoạt động như trước.

### Phiên {#session}

```
GET /api/auth/session
```

Trả về thông tin phiên hiện tại nếu đã xác thực:

```json
{
  "authenticated": true,
  "userId": "abc123",
  "email": "user@example.com",
  "name": "Jane Doe"
}
```

Trả về `401` nếu chưa xác thực.

### Ứng dụng {#apps}

```
GET /api/auth/apps
```

Trả về các liên kết ứng dụng của tenant cho trình khởi chạy "quay lại ứng dụng" trên trang tài khoản: các client đang bật có home URI (`initiateLoginUri` được ưu tiên hơn `clientUri`). Mỗi mục là `{ clientId, clientName, homeUri, logoUri, isDefault }`; đúng một ứng dụng được đánh dấu mặc định (client được gắn cờ, hoặc client duy nhất có home URI). Yêu cầu xác thực bằng cookie.

### Hồ sơ (tự phục vụ) {#profile-self-service}

```
GET   /api/auth/profile
PATCH /api/auth/profile
```

Người dùng đã xác thực đọc/cập nhật các trường hồ sơ không nhạy cảm của chính mình: `firstName`, `lastName`, `companyName`, `phone`, `locale`. Các trường null được giữ nguyên; email, mật khẩu, vai trò, trạng thái hoạt động và tổ chức **không** chỉnh sửa được ở đây. Cả hai đều trả về hồ sơ `{ email, emailConfirmed, firstName, lastName, companyName, phone, locale }`. `GET` còn trả về `accountExport` và `accountErasure`, cho biết trang tài khoản có cung cấp chức năng xuất dữ liệu và xóa tài khoản hay không (xem [`Auth:ShowAccountExport` / `Auth:ShowAccountErasure`](configuration#authentication)). Một `PATCH` trùng với một thay đổi khác của tài khoản sẽ được áp dụng lại lên trên thay đổi đó; nếu tài khoản cứ thay đổi liên tục, phản hồi là `409 concurrent_update` và không có gì được ghi. Một trường được gửi với đúng giá trị mà tài khoản có khi yêu cầu đọc nó sẽ giữ nguyên như thay đổi kia đã đặt.

### Các phiên (tự phục vụ) {#sessions-self-service}

```
GET    /api/auth/sessions
DELETE /api/auth/sessions/{sessionId}
POST   /api/auth/sessions/revoke-others
```

Liệt kê và kết thúc các phiên SSO của chính người dùng đã xác thực. Những endpoint này cần phiên phía máy chủ, vốn là tùy chọn bật thêm: gọi `AddAuthagonalServerSideSessions(configuration)` sau `AddAuthagonal` (Azure Table Storage, đọc `Storage:ConnectionString` hoặc `Storage:TableServiceUri`), hoặc đăng ký `ITicketStore` và `IUserSessionRegistry` của riêng bạn. Khi không có registry, `GET` trả về danh sách rỗng, `revoke-others` trả về `{ "revoked": 0 }` và `DELETE` trả về `404 not_supported`. Các route `DELETE` và `POST` yêu cầu một request cùng origin. Khi một trình duyệt có cookie trỏ tới phiên không thể đọc hoặc giải mã đăng nhập, phiên đó bị xóa, nên bản sao của cookie cũ sau đó không mở được gì nữa. Lần đăng nhập không đọc phiên cũ, và chỉ chờ việc xóa tối đa 2 giây. Nó vẫn thành công ngay cả khi việc xóa thất bại hoặc lâu hơn thế: một cảnh báo được ghi vào log, và cookie cũ mở lại phiên cũ khi phiên đó đọc được, cho đến khi hết hạn. Nếu phiên cũ thuộc về người dùng khác, mục của nó vẫn nằm trong danh sách của người dùng đó cho đến khi hết hạn hoặc bị thu hồi. Việc xóa phiên cũ gỡ mục của nó khỏi danh sách nhưng vẫn giữ các grant của nó: chúng tồn tại cho đến khi hết hạn, và `POST /revoke-others` hoặc việc gỡ sự đồng ý dành cho ứng dụng sẽ kết thúc chúng. Lần đăng nhập đè lên một phiên đọc được cũng xóa phiên đó, và nếu việc xóa thất bại thì lần đăng nhập thất bại. Nếu sau 2 giây việc xóa vẫn đang chạy, nó được để chạy tiếp và lần đăng nhập tiếp tục: cho đến khi xóa xong, cookie cũ vẫn mở được phiên cũ, và nếu xóa thất bại thì vẫn mở được cho đến khi phiên hết hạn hoặc bị thu hồi.

`GET` trả về các phiên, hoạt động mới nhất trước:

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

`DELETE` kết thúc một phiên và trả về `{ "revoked": 1 }`, hoặc `404 session_not_found`. `POST /revoke-others` kết thúc mọi phiên trừ phiên của bên gọi và trả về `{ "revoked": <count> }`. Cả hai cũng thông báo cho các relying party của từng phiên bị kết thúc (đăng xuất back-channel và front-channel) và thu hồi các grant gắn với phiên đó, nên refresh token lưu trên thiết bị đó sẽ ngừng hoạt động. Trang tài khoản trong giao diện đăng nhập hiển thị danh sách này khi có một registry được đăng ký.

`POST /revoke-others` cũng kết thúc các thiết bị được phê duyệt từ trình duyệt này qua [device flow](#device-authorization-rfc-8628). Một thiết bị như vậy mang `sid` của trình duyệt này, và các refresh grant của nó ghi lại, qua mọi lần xoay vòng, rằng chúng đến từ device flow; chúng bị thu hồi, cùng với các access token được cấp theo chúng. Một refresh grant của phiên hiện tại không ghi lại cách nó được cấp, tức là do bản phát hành trước ghi, cũng bị kết thúc vì nó có thể là của một thiết bị: relying party đã đăng nhập từ trình duyệt này trước khi nâng cấp sẽ đăng nhập lại. Không có back-channel logout nào được gửi cho phiên hiện tại, và thiết bị đã được phê duyệt nhưng chưa nhận token vẫn sẽ nhận được.

Các grant được đối chiếu theo `sid` mà chúng mang. Grant của một phiên không thể biết `sid` (một mục do bản phát hành trước ghi mà nút này không đọc được ticket, hoặc một lần đăng nhập không có claim `sid`) được giữ nguyên. Registry tự viết có `SessionId` không phải là `sid` đó thì đặt `SessionDescriptor.GrantSessionId`. Thư viện không có route quản trị nào kết thúc một phiên đơn lẻ: host kết thúc phiên qua `IUserSessionRegistry.RevokeAsync` thì xóa grant của phiên bằng `GrantRevocation.RevokeSessionGrantsAsync` với giá trị đó.

### Kiểm tra SSO {#sso-check}

```
GET /api/auth/sso-check?email=user@acme.com
```

Kiểm tra xem tên miền email có yêu cầu SSO hay không:

```json
{
  "ssoRequired": true,
  "providerType": "saml",
  "connectionId": "acme-azure",
  "redirectUrl": "/saml/acme-azure/login"
}
```

Nếu không yêu cầu SSO:

```json
{
  "ssoRequired": false
}
```

### Phương thức đăng nhập {#sign-in-methods}

```
GET /api/auth/sign-in-methods?email=user@acme.com
```

Ẩn danh như bước kiểm tra SSO và chỉ đọc từ miền của email, nên không bao giờ cho biết tài khoản có tồn tại hay không. Nó trả lời [quy tắc đăng nhập](organizations#sign-in-rules) của một tổ chức cho phép địa chỉ này dùng những phương thức nào, để ứng dụng đăng nhập chỉ hiển thị những phương thức đó, kèm thông báo rằng tổ chức giới hạn cách thành viên đăng nhập:

```json
{
  "restricted": true,
  "methods": [
    { "id": "acme-entra", "type": "oidc", "name": "Acme Entra" },
    { "id": "passkey", "type": "passkey", "name": "Passkey" }
  ]
}
```

`type` là `password`, `passkey`, `oidc` hoặc `saml`; `id` là `password`, `passkey` hoặc id của kết nối, và `name` là tên hiển thị của kết nối. Không có gì khác về quy tắc được trả về: không có id tenant, không có pin, không có tổ chức. Địa chỉ không có quy tắc, địa chỉ sai định dạng và địa chỉ bị thiếu đều trả lời `{ "restricted": false, "methods": [] }`, và ứng dụng đăng nhập hiển thị mọi phương thức như trước. Truy vấn này chỉ là gợi ý cho giao diện đăng nhập. Việc thực thi không phụ thuộc vào nó, vì mỗi lối vào tự hỏi quy tắc.

### Từ chối do quy tắc đăng nhập {#sign-in-rule-refusals}

Khi [quy tắc đăng nhập](organizations#sign-in-rules) của một tổ chức từ chối một lần đăng nhập, đăng nhập bằng mật khẩu, hoàn tất đăng nhập không mật khẩu, đăng ký, quên mật khẩu và đặt lại mật khẩu đều trả về `403`:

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

| `error` | Ý nghĩa |
|---|---|
| `sign_in_method_not_allowed` | Phương thức không nằm trong số được quy tắc cho phép. `error_description` nêu các phương thức được phép. |
| `sign_in_account_not_managed` | Kết nối được phép, nhưng token của nó không đến từ tenant Entra đã ghim (`tid`) hoặc miền được lưu trữ (`hd`) của tổ chức, hoặc không mang claim đó. `error_description` nêu tài khoản cần dùng thay thế. |

`allowedMethods` liệt kê những gì quy tắc cho phép, theo dạng của truy vấn ở trên: kết nối trước, rồi passkey, rồi mật khẩu. `error_description` bằng tiếng Anh; giao diện đăng nhập nên hiển thị bản dịch riêng của `error`.

Callback OIDC và ACS của SAML từ chối bằng chuyển hướng, trước khi tạo bất kỳ người dùng nào, đến địa chỉ quay về của chính lần đăng nhập đó. Trong luồng thông thường, đó là `/connect/authorize`, nơi gửi cho ứng dụng đăng nhập `?error=<code>` mà không kèm mô tả, nên giao diện đăng nhập tự xây dựng phải hiển thị câu của riêng nó cho mã đó. Lần đăng nhập bắt đầu bằng `idp_hint`, hoặc được định tuyến đến kết nối của một tổ chức trước khi có ai đăng nhập, thì trả lỗi về cho ứng dụng, trên `redirect_uri` của nó.

Một đăng nhập công ty mà tài khoản đã có, và không chứng minh được [địa chỉ đã đổi](scim#a-change-of-address) của tài khoản, cũng quay về theo cách đó, với `error=address_changed`: về ứng dụng đăng nhập dưới dạng `?error=address_changed`, hoặc về ứng dụng trên `redirect_uri` của nó, kèm `error_description`. Khi việc đặt lại mật khẩu [không phải là đường vào](scim#how-the-person-gets-back-in), mã ở cả hai nơi là `address_changed_contact_admin`.

Một phiên hiện có được kiểm tra lại theo quy tắc. Tại `/connect/authorize`, phiên có phương thức không còn được phép sẽ bị đăng xuất và chuyển đến đăng nhập (`login_required` với `prompt=none`), và refresh bị từ chối bằng `invalid_grant` mà vẫn giữ grant, nên phiên quay lại khi quy tắc cho phép lại phương thức của phiên. Token do `POST /api/v1/token` phát hành được miễn. Xem [Phiên được kiểm tra lại](organizations#a-session-is-checked-again).

### Chính sách mật khẩu {#password-policy}

```
GET /api/auth/password-policy
```

Trả về các yêu cầu mật khẩu của máy chủ (cấu hình qua `PasswordPolicy` trong phần thiết lập):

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

Giao diện đăng nhập mặc định gọi endpoint này trên trang đặt lại mật khẩu để hiển thị các yêu cầu một cách động.

## Yêu cầu mật khẩu mặc định {#default-password-requirements}

Với cấu hình mặc định, mật khẩu phải đáp ứng tất cả các điều kiện sau:

- Ít nhất 8 ký tự
- Ít nhất một chữ hoa
- Ít nhất một chữ thường
- Ít nhất một chữ số
- Ít nhất một ký tự không phải chữ hoặc số
- Ít nhất 2 ký tự khác nhau

Có thể tùy chỉnh các yêu cầu này qua phần cấu hình `PasswordPolicy`, xem [Cấu hình](configuration).

## Endpoint MFA {#mfa-endpoints}

### Xác minh MFA {#mfa-verify}

```
POST /api/auth/mfa/verify
Content-Type: application/json

{
  "challengeId": "a1b2c3...",
  "method": "totp",
  "code": "123456"
}
```

Xác minh một thử thách MFA. Khi thành công, đặt auth cookie và trả về thông tin người dùng. Nếu thử thách đến từ một lần đăng nhập bằng mật khẩu của người dùng bị gắn cờ phải đổi mật khẩu, một mã đúng sẽ được trả lời bằng `403 password_change_required` kèm một `resetToken` thay vào đó (thử thách bị tiêu thụ và không có cookie nào được đặt; xem [Đăng nhập](#login)). Tài khoản bị vô hiệu hóa sau bước đăng nhập đầu tiên nhận `403 account_disabled`, trước khi bất kỳ mã nào được kiểm tra hay tiêu thụ.

**Phương thức:**

| `method` | Trường bắt buộc | Mô tả |
|---|---|---|
| `totp` | `code` (6 chữ số) | Mật khẩu dùng một lần theo thời gian từ ứng dụng xác thực |
| `webauthn` | `assertion` (chuỗi JSON) | Phản hồi assertion WebAuthn từ `navigator.credentials.get()` |
| `recovery` | `code` (`XXXX-XXXX`) | Mã khôi phục dùng một lần (bị tiêu thụ khi sử dụng) |

**Cơ chế thử lại:** một mã sai **không** làm mất thử thách, mã được kiểm tra trước và thử thách chỉ bị tiêu thụ khi thành công, nên người dùng có thể thử lại cùng `challengeId` sau khi gõ nhầm một chữ số (`401 invalid_code` / `assertion_failed`). Mỗi thử thách chịu được **5 lần thử thất bại**; lần thất bại thứ 5 tiêu thụ thử thách và trả về `401 too_many_attempts`, buộc phải đăng nhập lại từ đầu (điều này giới hạn việc dò TOTP ở 5 lần đoán mỗi thử thách). Thử thách cũng hết hạn (mặc định 5 phút, `Auth:MfaChallengeExpiryMinutes`); một `challengeId` đã hết hạn, không tồn tại, hoặc đã bị tiêu thụ sẽ trả về `invalid_challenge`. Mã TOTP còn được bảo vệ chống phát lại, một mã thuộc bước thời gian đã được dùng sẽ bị từ chối.

Yếu tố sai được tính vào cùng cơ chế khóa tài khoản như mật khẩu sai (`Auth:MaxFailedAttempts`), và một tài khoản bị khóa bị từ chối tại đây với `423 locked_out`. Với tài khoản có yếu tố thứ hai, bước mật khẩu giữ nguyên bộ đếm; bộ đếm được xóa khi lần đăng nhập hoàn tất.

### Thay đổi yếu tố {#changing-factors}

Khi tài khoản có một yếu tố thứ hai đang hoạt động, `totp/setup`, `totp/confirm`, `webauthn/setup`, `webauthn/confirm`, `recovery/generate` và `DELETE credentials/{credentialId}` cần một phiên đã hoàn tất xác thực đa yếu tố, nếu không sẽ trả về `403`:

```json
{ "error": "mfa_required", "message": "Sign in again with your second factor to change your sign-in methods." }
```

Yếu tố đầu tiên có thể được đăng ký từ một phiên chỉ đăng nhập bằng mật khẩu. Security stamp được xoay vòng trước khi yếu tố có hiệu lực, nên các phiên khác kết thúc, và phiên hiện tại được cấp lại. Các endpoint này trả lời `401` cho một phiên được cấp dưới stamp trước đó. Một setup token được cấp dưới stamp trước đó được trả lời `401` chừng nào tài khoản chưa có yếu tố thứ hai nào đang hoạt động, và `403` `mfa_required` khi đã có. `/api/auth/mfa/verify` trả lời `invalid_challenge` cho một thử thách được cấp dưới stamp trước đó. Liên kết xác minh email được gửi trước khi đăng ký cũng không còn dùng được. Người dùng có mật khẩu xác nhận địa chỉ bằng cách đặt lại mật khẩu; với tài khoản không có mật khẩu, quản trị viên gửi một email xác minh mới (`POST /api/v1/profile/{userId}/send-verification-email`, xem [Admin API](admin-api#send-verification-email)).

### Trạng thái MFA {#mfa-status}

```
GET /api/auth/mfa/status
```

Trả về các phương thức MFA mà người dùng đã đăng ký. Yêu cầu xác thực bằng cookie hoặc header `X-MFA-Setup-Token`.

```json
{
  "enabled": true,
  "offered": true,
  "methods": [
    { "id": "cred-id", "type": "totp", "name": "Authenticator app", "createdAt": "...", "lastUsedAt": "..." }
  ]
}
```

`offered` là `false` khi `MfaPolicy` của mọi client đều là `Disabled`, tức là tenant đã tắt MFA, để giao diện thiết lập có thể tự ẩn. Các mục mã khôi phục còn mang thêm `isConsumed`.

### Thiết lập TOTP {#totp-setup}

```
POST /api/auth/mfa/totp/setup
→ { "setupToken": "...", "qrCodeDataUri": "data:image/png;base64,...", "manualKey": "BASE32..." }

POST /api/auth/mfa/totp/confirm
{ "setupToken": "...", "code": "123456" }
→ { "success": true }
```

Khi bước xác nhận là bước cuối của một lần đăng nhập bằng mật khẩu của người dùng bị gắn cờ phải đổi mật khẩu (nó được thực hiện bằng setup token), việc đăng ký vẫn có hiệu lực, setup token bị tiêu thụ, và câu trả lời là `403 password_change_required` kèm một `resetToken` (xem [Đăng nhập](#login)). Bước xác nhận WebAuthn bên dưới cũng làm như vậy.

Với setup token, việc xác nhận sẽ hoàn tất một lần đăng nhập, nên tài khoản đang bị khóa bị từ chối với `423 locked_out`, giống như `/api/auth/mfa/verify` từ chối nó. Điều này cũng đúng với bước xác nhận WebAuthn bên dưới.

Xác nhận yếu tố đầu tiên cũng bật xác thực đa yếu tố cho tài khoản. Khi không ghi được thay đổi đó vì tài khoản cứ thay đổi liên tục, yếu tố bị gỡ trở lại và phản hồi là `409 concurrent_update`: không có gì được đăng ký. Hãy bắt đầu lại việc thiết lập từ cùng phiên đó, hoặc bằng chính setup token đó, token này hết hạn đúng vào lúc nó vốn sẽ hết hạn; nếu trong thời gian đó người khác đã kết thúc các phiên của tài khoản, hãy đăng nhập lại. Điều này cũng đúng với bước xác nhận WebAuthn bên dưới.

### Thiết lập WebAuthn / passkey {#webauthn--passkey-setup}

```
POST /api/auth/mfa/webauthn/setup
→ { "setupToken": "...", "options": { /* PublicKeyCredentialCreationOptions */ } }

POST /api/auth/mfa/webauthn/confirm
{ "setupToken": "...", "attestationResponse": "..." }
→ { "success": true, "credentialId": "..." }
```

Việc đăng ký passkey yêu cầu **đã có một thông tin xác thực TOTP được xác nhận trước** (`400 totp_required_first`), passkey là một tiện ích theo từng thiết bị được xây trên một yếu tố nền tảng có thể mang theo, nên một tài khoản không bao giờ rơi vào tình trạng chỉ có passkey và bị khóa vào một thiết bị. Người dùng có tên miền email được định tuyến qua SSO không thể đăng ký passkey cục bộ (`400 sso_managed`), vì như vậy sẽ vượt qua IdP của tenant. Một credential ID đã được đăng ký cho **bất kỳ** tài khoản nào, kể cả chính tài khoản đang đăng ký, sẽ bị từ chối với `409 credential_already_registered`, vì một bản trùng lặp sẽ khởi động lại bộ đếm chữ ký của thông tin xác thực đó và khiến hai bản ghi dùng chung một mục tra cứu.

### Mã khôi phục {#recovery-codes}

```
POST /api/auth/mfa/recovery/generate
→ { "codes": ["ABCD-1234", "EFGH-5678", ...] }
```

Sinh 10 mã khôi phục dùng một lần. Yêu cầu đã đăng ký ít nhất một phương thức chính (TOTP hoặc WebAuthn). Sinh lại sẽ thay thế toàn bộ mã khôi phục hiện có.

### Gỡ thông tin xác thực MFA {#remove-mfa-credential}

```
DELETE /api/auth/mfa/credentials/{credentialId}
→ { "success": true }
```

Gỡ một thông tin xác thực MFA cụ thể. Nếu phương thức chính cuối cùng bị gỡ, MFA sẽ bị tắt cho người dùng. Yêu cầu một phiên cookie thật, setup token sẽ bị từ chối với `403 session_required` (setup token chỉ tồn tại để thêm yếu tố đầu tiên, không bao giờ để hạ cấp MFA).

### Đăng nhập bằng passkey không mật khẩu {#passwordless-passkey-login}

```
POST /api/auth/mfa/passwordless/begin
→ { "challengeId": "...", "options": { /* PublicKeyCredentialRequestOptions */ } }

POST /api/auth/mfa/passwordless/complete
{ "challengeId": "...", "assertion": "..." }
→ { "userId": "...", "email": "...", "name": "..." }
```

Đăng nhập bằng thông tin xác thực có thể khám phá (passkey lưu trên thiết bị) mà không cần ngữ cảnh người dùng từ trước: `begin` phát hành một thử thách assertion với danh sách `allowCredentials` rỗng, và `complete` phân giải người dùng **từ** passkey được chọn, xác minh assertion, rồi đăng nhập cho họ (phiên mang dấu MFA, vì passkey là xác thực mạnh chống phishing). Vì chưa có người dùng nào được xác định trước nghi thức này, bước 6 của WebAuthn §7.2 khiến user handle của authenticator trở thành bắt buộc ở đây: một assertion không có user handle bị từ chối với `401 user_handle_required`, và một assertion nêu một tài khoản khác với chủ sở hữu của thông tin xác thực bị từ chối với `401 credential_not_found`. Nếu tên miền email của người dùng được phân giải định tuyến qua SSO, việc đăng nhập bị từ chối với `409 sso_required` + `redirectUrl` để một passkey cục bộ không thể lách qua một IdP bắt buộc.

Nếu [quy tắc đăng nhập](organizations#sign-in-rules) của tổ chức người dùng loại passkey, `complete` bị từ chối với `403` ở [Từ chối do quy tắc đăng nhập](#sign-in-rule-refusals), sau bước kiểm tra `sso_required`. Đăng nhập bằng passkey được tính là `passkey`.

Chừng nào [việc đổi địa chỉ](scim#a-change-of-address) của một thư mục chưa được chứng minh, passkey vượt qua các bước kiểm tra này được trả lời `403 address_changed`, hoặc `403 address_changed_contact_admin` khi một [quy tắc đăng nhập](organizations#sign-in-rules) loại mật khẩu.

## Ủy quyền thiết bị (RFC 8628) {#device-authorization-rfc-8628}

### Yêu cầu device code {#request-device-code}

```
POST /connect/deviceauthorization
Content-Type: application/x-www-form-urlencoded

client_id=my-cli&scope=openid+profile
```

Trả về một device code, một user code, và một verification URI:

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

Khi client nêu tên một [bộ thương hiệu](branding#branding-sets), `verification_uri_complete` còn kết thúc bằng `&client_id=...`, để các trang đăng nhập mang được bộ đó. `GET /device` chuyển `user_code` và `client_id` tiếp tới trang `/device` của ứng dụng đăng nhập. `verification_uri` không bao giờ mang client.

`expires_in` lấy từ `DeviceCodeLifetimeSeconds` của client (mặc định 300). Thiết bị hiển thị `verification_uri` và `user_code` cho người dùng, rồi thăm dò token endpoint với `device_code`, không nhanh hơn mỗi `interval` giây một lần, nếu không token endpoint sẽ trả lời `slow_down` (RFC 8628 §3.5). Khi người dùng chưa chấp thuận, token endpoint trả về `authorization_pending`. Người dùng truy cập verification URI, đăng nhập, và nhập user code để chấp thuận.

### Hiển thị request trước khi chấp thuận {#show-the-request-before-approving}

```
GET /api/auth/device/info?user_code=ABCD-EFGH
```

Yêu cầu xác thực bằng cookie. Mô tả những gì mã sẽ cấp, để màn hình chấp thuận có thể cho người dùng thấy ứng dụng nào đang yêu cầu trước khi họ chấp thuận (một device flow do kẻ tấn công khởi tạo và được chấp thuận qua một lời nhắc mơ hồ chính là kiểu chấp thuận bất hợp pháp mà RFC 8628 §5.4 cảnh báo):

```json
{
  "clientId": "my-cli",
  "clientName": "My CLI",
  "clientUri": "https://example.com",
  "logoUri": null,
  "scopes": ["openid", "profile"]
}
```

`scopes` là những gì thực sự sẽ được cấp, sau phép kiểm tra vai trò theo từng người dùng trên các scope giới hạn theo vai trò, không phải request thô. Lỗi: `401 not_authenticated`, `400 user_code_required`, `400 invalid_user_code` (không tồn tại, đã bị tiêu thụ hoặc đã hết hạn), `400 expired`. Nó dùng chung bộ đếm giới hạn tần suất với việc chấp thuận (bên dưới).

### Chấp thuận thiết bị {#approve-device}

```
POST /api/auth/device/approve
Content-Type: application/x-www-form-urlencoded

user_code=ABCD-EFGH&scopes=openid+profile
```

Yêu cầu xác thực bằng cookie và một request cùng origin. `scopes` là tùy chọn (phân cách bằng dấu cách): nó chỉ có thể thu hẹp những gì người dùng được hưởng, không bao giờ mở rộng, và bỏ trống nó sẽ cấp mọi thứ được hưởng. Chấp thuận device code cho người dùng hiện tại và trả về `200 { "approved": true }`. Sau đó thiết bị có thể đổi device code lấy token qua token endpoint bằng loại grant `urn:ietf:params:oauth:grant-type:device_code`.

Mã được gửi lên được chuẩn hóa theo RFC 8628 §6.1 trước khi tra cứu: nó được chuyển thành chữ hoa và mọi ký tự nằm ngoài bảng chữ cái 31 ký tự của mã đều bị loại bỏ. `ABCD-EFGH`, `abcd-efgh`, `ABCDEFGH`, `ABCD EFGH` và một bản sao chép-dán đã biến dấu gạch nối thành dấu gạch ngang dài đều là cùng một mã. Dấu gạch nối tồn tại chỉ để mã dễ đọc to hơn.

| Trạng thái | `error` | Ý nghĩa |
|---|---|---|
| 400 | `user_code_required`, `invalid_user_code`, `expired` | Như với `info` |
| 401 | `not_authenticated` | Security stamp của tài khoản đã thay đổi kể từ khi phiên này đăng nhập, hoặc người dùng đã bị vô hiệu hóa hay xóa. Phiên bị đăng xuất |
| 400 | `invalid_scope` | `scopes` được cung cấp nhưng không có scope nào trong đó là scope người dùng được hưởng |
| 403 | `access_denied` | Người dùng không được hưởng scope nào trong số được yêu cầu (`Scope.AllowedRoles`) |
| 403 | `mfa_enrolment_required` | Chính sách MFA hiệu lực của client là `Required` và người dùng chưa có yếu tố thứ hai; hãy đăng ký, rồi chấp thuận lại |

Việc nhập mã bị giới hạn ở mười lần thử mỗi phút cho mỗi chủ thể (RFC 8628 §5.1), dùng chung giữa `info`, `approve` và `deny`; lần thứ mười một trả về `429`. Bộ đếm đó tính theo từng node với bộ giới hạn tần suất trong tiến trình mặc định, nên một bản triển khai nhiều replica cũng nên áp giới hạn ở tầng biên.

### Từ chối thiết bị {#deny-device}

```
POST /api/auth/device/deny
Content-Type: application/x-www-form-urlencoded

user_code=ABCD-EFGH
```

Yêu cầu xác thực bằng cookie và một request cùng origin. Ghi nhận việc người dùng từ chối và trả về `200 { "success": true }`. Lần thăm dò token endpoint tiếp theo của thiết bị nhận `access_denied` (RFC 8628 §3.5) thay vì `authorization_pending` cho tới khi mã hết hạn. Cùng các lỗi và bộ đếm giới hạn tần suất như `info`.

## Token introspection (RFC 7662) {#token-introspection-rfc-7662}

```
POST /connect/introspect
Content-Type: application/x-www-form-urlencoded
Authorization: Basic base64(client_id:client_secret)

token=eyJhbGci...
```

Hoặc với thông tin xác thực mã hóa trong form:

```
POST /connect/introspect
Content-Type: application/x-www-form-urlencoded

token=eyJhbGci...&client_id=my-app&client_secret=secret
```

Trả về metadata của token:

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

Token không còn hiệu lực hoặc không hợp lệ trả về `{ "active": false }`. Hỗ trợ cả access token JWT lẫn refresh token mờ.

Khi một thư mục đã gán cho tài khoản của token một địa chỉ email khác, phản hồi là `{ "active": false }` cho đến khi địa chỉ mới được chứng minh, và sau đó vẫn như vậy đối với token có từ trước khi chứng minh (xem [Đổi địa chỉ](scim#a-change-of-address)).

Server chưa đọc được khóa ký nào thì không thể đánh giá một JWT và trả về `503` `temporarily_unavailable` kèm `Retry-After: 30`, không phải `{ "active": false }`; refresh token, vốn không cần khóa, vẫn được introspect.

Nếu không đọc được một store trong lúc token đang được đánh giá, yêu cầu sẽ thất bại với `500` `server_error`, để `{ "active": false }` không bao giờ là câu trả lời cho một token mà không ai kiểm tra được. Hãy hỏi lại.

## Endpoint chấp thuận {#consent-endpoints}

### Thông tin chấp thuận {#consent-info}

```
GET /consent/info?client_id=my-app
```

Yêu cầu xác thực bằng cookie. Trả về thông tin chi tiết của client và các scope được yêu cầu cho trang chấp thuận. Các scope không được lấy từ query string: chúng là đề nghị mà authorize endpoint đã ghi lại cho người dùng và client này (sau khi lọc theo quyền hưởng của vai trò), nên một liên kết được chế tác không thể đặt tên của một client đáng tin cậy lên trên một danh sách quyền do bên gọi tự chọn.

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

`scopeDetails` song song với `scopes` (cùng thứ tự, mỗi scope một mục), nên một ứng dụng đăng nhập chỉ đọc `scopes` vẫn hoạt động bình thường. Mỗi mục mang phần trình bày đã đăng ký cho scope đó:

| Trường | Ý nghĩa |
|---|---|
| `name` | Tên scope, như trong `scopes`. |
| `displayName` | Tên hiển thị đã đăng ký, hoặc `null` khi scope chưa được đăng ký. |
| `description` | Mô tả đã đăng ký, hoặc `null`. |
| `emphasize` | `true` khi scope được đăng ký là có hệ quả lớn, để màn hình có thể làm nổi bật nó. Mặc định là `false`. |
| `required` | `true` khi scope được đăng ký là không thể từ chối: màn hình hiển thị nó ở trạng thái đã chọn và bị khóa. Mặc định là `false`. |
| `group` | Tiêu đề nhóm để xếp scope vào, hoặc `null` để hiển thị riêng. |

Một scope chưa được đăng ký cho ra `null` với `displayName`, `description` và `group` và `false` với hai cờ, và ứng dụng đăng nhập dùng cách diễn đạt của chính nó làm dự phòng. Xem [Scope](scopes) để biết cách đăng ký cách diễn đạt.

Lỗi:

| Trạng thái | Body | Khi nào |
|---|---|---|
| `401` | không có | Không có người dùng nào đang đăng nhập. |
| `404` | `{ "error": "client_not_found" }` | `client_id` không tồn tại. |
| `400` | `{ "error": "no_pending_consent_request" }` | Không có đề nghị chấp thuận nào còn hiệu lực cho người dùng và client này (chưa từng được ghi lại, hoặc đã hết hạn). |

### Gửi quyết định chấp thuận {#submit-consent}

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

Ghi nhận quyết định chấp thuận của người dùng (yêu cầu xác thực bằng cookie) và trả về `{ "redirect": "..." }` để SPA điều hướng tới. Khi cho phép, các scope được cấp sẽ được lưu (lọc theo `AllowedScopes` của client, một body bị sửa đổi không thể ghi lại các scope mà client không được phép yêu cầu) và redirect trỏ về luồng authorize. Với `"decision": "deny"`, redirect trỏ tới `redirect_uri` của client kèm lỗi `access_denied`. Request đã được push (`request_uri`) được trả lời theo cùng cách, tại `redirect_uri` và với `state` đã được push. Trang có thể đi theo câu trả lời này đúng như nó là: server chỉ đặt vào đó một `redirect_uri` mà client đã đăng ký, hoặc `/`. Trang chấp thuận do bạn tự viết không nên giới hạn nó theo URL trang chủ của các ứng dụng như `resolveRedirect` làm, vì client như vậy không nhất thiết có URL trang chủ và có thể ở loopback hoặc dùng scheme riêng; chỉ từ chối các scheme chạy được script (`javascript:`, `data:`, `vbscript:`, `blob:`).

Phiên có tài khoản đã thay đổi security stamp, hoặc có người dùng đã bị vô hiệu hóa hay xóa, không ghi nhận gì: phiên bị đăng xuất và nhận `401`.

### Liệt kê grant {#list-grants}

```
GET /consent/grants
```

Trả về mọi ứng dụng mà người dùng đã cấp quyền:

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

### Thu hồi grant {#revoke-grant}

```
DELETE /consent/grants/{clientId}
```

Thu hồi sự chấp thuận cho một ứng dụng cụ thể. Người dùng sẽ được yêu cầu chấp thuận lại ở lần đăng nhập tiếp theo.

## Discovery và khóa ký (JWKS) {#discovery-and-signing-keys-jwks}

Cả hai đều công khai và không cần xác thực. Chúng là thứ resource server dùng để kiểm tra các token mà máy chủ này phát hành.

```
GET /.well-known/openid-configuration
GET /.well-known/oauth-authorization-server
GET /.well-known/openid-configuration/jwks
```

- Hai đường dẫn metadata trả về cùng một tài liệu discovery; `jwks_uri` của nó là `{issuer}/.well-known/openid-configuration/jwks`.
- JWKS liệt kê mọi khóa ký chưa hết hạn (`kty`, `use`, `kid`, `alg`, và `crv`/`x`/`y` với các khóa EC). Việc xoay vòng công bố khóa tiếp theo trước nhiều ngày, nên một bản lưu đệm không bao giờ thiếu khóa đã dùng để ký một token.
- Các phản hồi mang `Cache-Control: public, max-age=3600`.
- Chỉ ký bằng ES256; discovery công bố `id_token_signing_alg_values_supported: ["ES256"]`.
- Issuer lấy từ `ITenantContext`, và các khóa lấy từ `IKeyManager`, nên một host đa tenant có key manager theo từng tenant sẽ phục vụ khóa theo từng tenant.
- Node chưa đọc được khóa ký nào trả về `503` `temporarily_unavailable` kèm `Retry-After: 30` cho JWKS, không phải một bộ khóa rỗng.

## Hành vi của authorization endpoint {#authorization-endpoint-behaviour}

`GET /connect/authorize` là điểm vào của luồng authorization code. Có hai hành vi quan trọng với bất kỳ ai xây dựng client hoặc giao diện đăng nhập dựa trên nó.

### Issuer trong phản hồi (RFC 9207) {#issuer-in-the-response-rfc-9207}

Mọi lần chuyển hướng về `redirect_uri` của client đều mang tham số truy vấn `iss` chứa issuer, khi thành công (cùng với `code` và `state`) và khi lỗi (cùng với `error`, `error_description` và `state`). Điều tương tự áp dụng cho lần chuyển hướng lỗi khi người dùng từ chối chấp thuận tại `/consent`. Tài liệu discovery công bố điều này bằng `authorization_response_iss_parameter_supported: true`. Một client làm việc với nhiều authorization server nên so sánh `iss` với issuer mà nó đã bắt đầu luồng, đó là cách chặn tấn công mix-up; các client bỏ qua tham số này không bị ảnh hưởng. Các lỗi phát sinh trước khi biết được một `redirect_uri` đáng tin cậy (`client_id` không tồn tại, một redirect URI chưa đăng ký) được trả về dưới dạng body lỗi JSON, không phải chuyển hướng, nên các lỗi đó không có `iss`.

### `prompt` và `max_age` {#prompt-and-max_age}

| Request | Hành vi |
|---|---|
| `prompt=login` | Phiên hiện có bị đăng xuất và người dùng được chuyển tới `/login` để xác thực lại. Giá trị `login` bị loại khỏi `returnUrl` để lần đăng nhập mới không bị buộc xác thực lại thành vòng lặp; `consent` được giữ lại và được hỏi sau khi đăng nhập. Với một [request được đẩy](par), prompt đi theo payload đã lưu, và vòng lặp được phá bằng cách yêu cầu `auth_time` của phiên phải bằng hoặc sau thời điểm request được đẩy (với lần đăng nhập qua một nhà cung cấp danh tính, là thời điểm lần đăng nhập đó hoàn tất tại đây) |
| `prompt=select_account` | Được xử lý như `prompt=login`: máy chủ giữ một phiên cho mỗi trình duyệt, nên việc chọn tài khoản chính là màn hình đăng nhập |
| `prompt=create` | Người dùng chưa xác thực được chuyển tới `/login/register` thay vì biểu mẫu đăng nhập. Một phiên hiện có thì cứ tiếp tục |
| `prompt=consent` | Màn hình chấp thuận được hiển thị ngay cả khi một grant đã lưu đủ đáp ứng request, một lần cho mỗi request (dấu đã đáp ứng chỉ dùng được một lần) |
| `prompt=none` | Không bao giờ hiển thị giao diện nào. Máy chủ trả lời bằng một lần chuyển hướng mang `login_required` (không có phiên), `interaction_required` (cần nâng cấp MFA hoặc đăng ký MFA) hoặc `consent_required` (cần chấp thuận) |
| `max_age=N` | Nếu `auth_time` của phiên cũ hơn `N` giây, không có, hoặc nhà cung cấp danh tính đã đăng nhập phiên đó [không nêu thời điểm](#a-provider-that-does-not-say-when-it-authenticated-the-user), người dùng được xác thực lại đúng như với `prompt=login`. `max_age=0` luôn xác thực lại. Khi người dùng được chuyển đi đăng nhập, `max_age` bị loại khỏi `returnUrl`, nên lần đăng nhập tiếp theo không bị yêu cầu hai lần |

`prompt=none` kết hợp với bất kỳ giá trị nào khác bị từ chối với `invalid_request`, cũng như mọi giá trị nằm ngoài `none`, `login`, `consent`, `select_account` và `create`. Host `Authagonal.Protocol` nhúng được xử lý `prompt=login`, `select_account`, `none` và `max_age` theo cùng cách, nhưng không có giao diện chấp thuận, nên nó trả lời `prompt=consent` bằng `consent_required`.

### Đăng nhập qua một nhà cung cấp danh tính {#sign-ins-through-an-identity-provider}

Khi authorize chuyển người dùng tới một kết nối SAML hoặc OIDC, `prompt=login` và `max_age` đi theo request. Một SAML AuthnRequest mang `ForceAuthn="true"` cho cả hai trường hợp. Một authorization request OIDC upstream mang `max_age=N` khi có `max_age`, và `prompt=login` khi có `prompt=login` hoặc `max_age=0`. Một `prompt=login` không kèm `max_age` riêng cũng gửi `max_age=0`, được OIDC Core coi là tương đương, để nhà cung cấp phải nêu `auth_time`. Chúng tới các endpoint liên kết trên `returnUrl` dưới dạng `upstream_reauth` và `upstream_age_limit`, nên giao diện đăng nhập tùy chỉnh phải chuyển `returnUrl` đi mà không thay đổi. Với một [request được đẩy](par), server cũng tự kiểm tra yêu cầu đã được đẩy.

`auth_time` của phiên, và do đó của ID token, là thời điểm mà provider cho biết đã xác thực người dùng: `AuthnInstant` của assertion, hoặc `auth_time` của id_token upstream. Một giá trị muộn hơn hiện tại được đọc là hiện tại. Giá trị bị thiếu cũng vậy, khi request không yêu cầu `prompt=login` lẫn `max_age`, hoặc khi kết nối chấp nhận điều đó ([bên dưới](#a-provider-that-does-not-say-when-it-authenticated-the-user)). Số thập phân hoặc chuỗi số được làm tròn xuống; giá trị không phải là số bị từ chối với `login_required` khi request có một trong hai tham số, còn nếu không thì được đọc là bị thiếu. Hoàn tất yếu tố thứ hai tại đây không làm nó thay đổi.

Nếu thời điểm đó quá cũ đối với request (hơn 5 phút với `prompt=login`, hơn `max_age` cộng 5 phút với `max_age`, 5 phút này dùng để bù chênh lệch đồng hồ), không phiên nào được tạo, và client nhận `error=login_required` tại redirect URI của nó.

#### Provider không cho biết đã xác thực người dùng khi nào {#a-provider-that-does-not-say-when-it-authenticated-the-user}

Một id_token upstream không có `auth_time`, hoặc một assertion không có `AuthnInstant`, không thể đáp ứng `prompt=login` hay `max_age`: không có phiên nào được tạo và client nhận `error=login_required`, cả tại callback của provider lẫn khi một request đã đẩy (PAR) được tiếp tục. Một phiên do provider như vậy đăng nhập cũng không đáp ứng được `max_age` về sau: người dùng được chuyển đi đăng nhập lại, và khi đó provider phải nêu thời điểm. Request không có tham số nào trong hai tham số này thì không bị ảnh hưởng.

- [Microsoft Entra ID](https://learn.microsoft.com/en-us/entra/identity-platform/optional-claims-reference) chỉ gửi `auth_time` khi claim này được thêm vào app registration dưới dạng optional claim. Hãy thêm nó.
- [Google](https://developers.google.com/identity/openid-connect/reference) chỉ gửi `auth_time` khi authorization request yêu cầu nó trong tham số `claims`, mà Authagonal không thêm vào, và không ghi nhận `prompt=login` hay `max_age` trong tài liệu. Nếu các client gửi một trong hai vẫn phải đăng nhập được qua Google, hãy bật `AllowUnstatedAuthTime` cho kết nối đó.

`AllowUnstatedAuthTime` được đặt theo từng kết nối, OIDC hoặc SAML, và mặc định tắt. Khi bật, việc thiếu thời điểm được chấp nhận và `auth_time` là thời điểm lần đăng nhập hoàn tất tại đây. Điều đó không cho thấy provider đã xác thực lại người dùng, nên client gửi `prompt=login` hoặc `max_age` không có được bảo đảm đó từ kết nối này. Thời điểm mà provider có nêu vẫn được kiểm tra. Đặt nó khi tạo kết nối, sau đó qua [Admin API](admin-api), hoặc trong cấu hình nạp sẵn, có giá trị được ghi ở mỗi lần khởi động. Một phiên được tạo khi cờ đang bật giữ sự chấp nhận đó cho đến khi kết thúc.

Khi không có tham số nào trong hai tham số, provider không được yêu cầu gì, và `auth_time` vẫn là thời điểm mà provider báo: khi provider dùng lại phiên của chính nó, giá trị này có thể đã cũ hàng giờ hoặc hàng ngày. Máy chủ không có tuổi tối đa mặc định cho client. Một client kiểm tra `auth_time` theo giới hạn riêng nên gửi giới hạn đó dưới dạng `max_age`.

## Xây dựng giao diện đăng nhập tùy chỉnh {#building-a-custom-login-ui}

SPA mặc định (`login-app/`) là một bản cài đặt của API này. Để xây dựng giao diện của riêng bạn:

1. Phục vụ giao diện của bạn tại các đường dẫn `/login`, `/forgot-password`, `/reset-password`, `/consent`, `/device`
2. Authorize endpoint chuyển hướng người dùng chưa xác thực tới `/login?returnUrl={encoded-authorize-url}`
3. Sau khi đăng nhập thành công (cookie đã được đặt), chuyển hướng người dùng tới `returnUrl`
4. Liên kết đặt lại mật khẩu dùng `{Issuer}/login/reset-password?p={token}` (SPA đăng nhập được gắn dưới `/login`), theo sau là `&returnUrl=...` hoặc `&continue_client=...` khi yêu cầu đến kèm một lần đăng nhập (xem [Quên mật khẩu](#forgot-password)). Hãy giữ nó trên các liên kết quay lại đăng nhập và yêu cầu lại của bạn
5. Giữ `returnUrl`, `continue_client` và `client_id` của trang thiết bị trên các liên kết của riêng bạn, kể cả `returnUrl` mà bạn dùng khi đưa một người chưa đăng nhập đi đăng nhập. [Bộ thương hiệu](branding#how-a-page-finds-its-client) tìm client dựa vào chúng
6. Lỗi mà nhà cung cấp OIDC trả về khi quay lại sẽ đến `/login?error=oidc_error&error_description=...`, kèm `returnUrl` của lần đăng nhập nếu host có [bộ thương hiệu](branding#branding-sets), lần đăng nhập đó có `returnUrl` và `state` được trả về khớp với cookie của trình duyệt

Giao diện của bạn phải được phục vụ từ **cùng origin** với API vì:
- Xác thực bằng cookie dùng `SameSite=Lax` + `HttpOnly`
- Authorize endpoint chuyển hướng tới `/login` (đường dẫn tương đối)
- Liên kết đặt lại mật khẩu dùng `{Issuer}/login/reset-password`
