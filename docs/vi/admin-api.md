---
layout: default
title: Admin API
locale: vi
---

# Admin API

Các endpoint quản trị yêu cầu một JWT access token mang scope `authagonal-admin` (có thể cấu hình qua `AdminApi:Scope`).

Mọi endpoint đều nằm dưới `/api/v1/`.

## Khởi tạo admin token đầu tiên {#bootstrapping-the-first-admin-token}

Mọi endpoint `/api/v1/*` đều yêu cầu một bearer token mang scope quản trị, nhưng chính admin API (và [đăng ký client động](client-registration)) lại **từ chối tạo hoặc cập nhật bất kỳ client nào giữ scope đó** (`403 forbidden_scope`), nên một client được tạo lúc chạy không bao giờ có thể leo thang thành quản trị. Cách duy nhất để tạo admin token là một **client được nạp từ cấu hình**: các mục trong phần cấu hình `Clients:` được `ClientSeedService` upsert lúc khởi động, và cấu hình được tin cậy, cơ chế chặn scope bị cấm chỉ áp dụng cho các API lúc chạy.

Nạp một client `client_credentials` có scope quản trị trong `appsettings.json` (hoặc các biến môi trường / kho secret tương đương):

```json
{
  "Clients": [
    {
      "Id": "admin-cli",
      "Name": "Admin CLI",
      "ClientSecret": "a-long-random-secret",
      "GrantTypes": ["client_credentials"],
      "Scopes": ["authagonal-admin"]
    }
  ]
}
```

(`ClientSecret` được hash lúc khởi động; hãy cung cấp `SecretHashes` thay vào đó nếu bạn chỉ muốn giữ một giá trị đã hash sẵn trong cấu hình. `ClientId`/`ClientName`/`AllowedGrantTypes`/`AllowedScopes` được chấp nhận làm bí danh cho `Id`/`Name`/`GrantTypes`/`Scopes`.)

Sau đó đổi thông tin xác thực lấy token tại token endpoint tiêu chuẩn:

```bash
curl -X POST https://auth.example.com/connect/token \
  -H "Content-Type: application/x-www-form-urlencoded" \
  -d "grant_type=client_credentials" \
  -d "client_id=admin-cli" \
  -d "client_secret=a-long-random-secret" \
  -d "scope=authagonal-admin"
```

```json
{ "access_token": "eyJhbGci...", "token_type": "Bearer", "expires_in": 1800, "scope": "authagonal-admin" }
```

Grant `client_credentials` kiểm tra scope được yêu cầu với `AllowedScopes` của client; vì client được nạp sẵn giữ `authagonal-admin`, token được phát hành. Dùng nó dưới dạng `Authorization: Bearer {access_token}` trong mọi lời gọi quản trị:

```bash
curl https://auth.example.com/api/v1/clients -H "Authorization: Bearer eyJhbGci..."
```

Hãy giữ secret của client được nạp sẵn trong kho secret của bản triển khai; xoay vòng nó là một thay đổi cấu hình + khởi động lại.

## Người dùng {#users}

### Lấy người dùng {#get-user}

```
GET /api/v1/profile/{userId}
```

Trả về hồ sơ cùng những gì một bảng điều khiển hỗ trợ cần để chẩn đoán sự cố đăng nhập:
`emailConfirmed`, `isActive`, `lockoutEnd`, `accessFailedCount`, `roles`, các
`externalLogins` đã liên kết, và `hasPassword` (chỉ cho biết có hay không, không bao giờ trả hash). Trường cuối cùng đó là khác biệt
giữa "họ đã quên mật khẩu" và "họ chưa từng có mật khẩu, họ đăng nhập bằng SSO",
hai lời khuyên hoàn toàn trái ngược nhau.

Trả về thông tin chi tiết của người dùng, bao gồm các liên kết external login. `phone` đi kèm `phoneNumberConfirmed`, cho biết số điện thoại đã được xác nhận hay chưa (được [di chuyển từ Duende](migration) mang sang từ cột `PhoneNumberConfirmed` của nguồn; là `false` với mọi người dùng khác). Nó không phải là claim của token hay userinfo: `phone_number_verified` không được phát ra.

### Người dùng có tồn tại không {#user-exists}

```
GET /api/v1/profile/{userId}/exists
```

Trả `204` nếu người dùng tồn tại, ngược lại `404` (một phép thăm dò sự tồn tại rẻ, không có body).

### Đăng ký người dùng {#register-user}

```
POST /api/v1/profile/
Content-Type: application/json

{
  "email": "user@example.com",
  "password": "SecurePass1!",
  "firstName": "Jane",
  "lastName": "Doe"
}
```

Tạo người dùng và gửi email xác minh. Trả `409 user_exists` nếu email đã được dùng.

Các trường tùy chọn chỉ dành cho admin: `userId` (id do bên gọi cung cấp, `409 user_id_in_use` khi trùng), `emailConfirmed` (tạo người dùng ở trạng thái đã xác minh, bỏ qua email xác minh), `companyName`, `organizationId`, `phone`, `locale`, và `customAttributes` (một map chuỗi được lưu trên người dùng và chuyển tiếp tới các đích cấp phát).

`skipProvisioning: true` tạo danh tính mà không chạy bước cấp phát. Nó dành cho một ứng dụng
của chính bạn mà BẢN THÂN nó là một đích cấp phát và đang dở dang việc thiết lập người dùng này: nó
gọi tới đây để tạo danh tính, không phải để bị gọi ngược lại về một người dùng mà nó đang tạo
dở. Không có cờ này, ứng dụng đó sẽ nhận lời gọi Try của chính nó cho một người dùng mới được dựng một nửa, chỉ mang những
thuộc tính còn sống sót qua vòng gọi, và nếu nó xử lý tiếp được thì cuối cùng sẽ cấp phát người dùng hai lần.

### Cập nhật người dùng {#update-user}

```
PUT /api/v1/profile/
Content-Type: application/json

{
  "userId": "user-id",
  "firstName": "Jane",
  "lastName": "Smith",
  "organizationId": "new-org-id"
}
```

`userId` là bắt buộc; mọi trường khác đều tùy chọn, chỉ các trường được cung cấp mới được cập nhật. Câu trả lời mang `phone` và `phoneNumberConfirmed` của người dùng cạnh các trường hồ sơ khác.

`isActive` vô hiệu hóa hoặc kích hoạt lại tài khoản. `emailConfirmed` (cũng chấp nhận dưới tên `emailVerified`)
đánh dấu địa chỉ là đã xác nhận mà không gửi thư xác minh, dùng khi quyền sở hữu địa chỉ đã được
xác lập bằng cách khác. Nó cũng mở tài khoản mà [một thư mục đã đổi địa chỉ](scim#a-change-of-address),
giữ lại các phương thức đăng nhập của nó, kể cả khi tài khoản đã hiển thị là đã xác nhận. Tài khoản như vậy chỉ được xác nhận bởi một
yêu cầu nêu địa chỉ đang được xác nhận, trong `email`: nếu thiếu nó, hoặc nêu một địa chỉ khác với địa chỉ của tài khoản, phản hồi là
`409 confirmed_email_required` và không có gì trong yêu cầu được áp dụng. `email` không được đọc cho mục đích nào khác và
không bao giờ thay đổi địa chỉ.

Thay đổi `organizationId`, hoặc vô hiệu hóa, sẽ kích hoạt:
- Xoay vòng SecurityStamp (vô hiệu hóa mọi phiên cookie trong vòng 30 phút)
- Thu hồi mọi refresh token

Một lệnh chặn chỉ có hiệu lực ở lần đăng nhập tiếp theo thì không phải là lệnh chặn, đó là lý do việc vô hiệu hóa thu hồi ngay
thay vì đợi hết hạn.

### Tìm kiếm người dùng {#search-users}

```
GET /api/v1/profile/search?q=jane&maxResults=20
```

Tìm kiếm theo tiền tố trên các chỉ mục email và tên. Trả về `{ "users": [ ... ] }`. Mỗi người dùng mang `phone` và `phoneNumberConfirmed`, người dùng của [Lấy người dùng theo email](#get-user-by-email) và [Liệt kê người dùng](#list-users) cũng vậy.

### Lấy người dùng theo email {#get-user-by-email}

```
GET /api/v1/profile/by-email?email=jane@example.com
```

Tra cứu chính xác, khác với tìm kiếm, vốn khớp theo tiền tố và có thể trả về nhiều người. Bên gọi
cần phân giải "địa chỉ này" thành "tài khoản này" muốn một câu trả lời hoặc không có gì. Trả `404` nếu không có người dùng như vậy.

### Liệt kê người dùng {#list-users}

```
GET /api/v1/profile?organizationId=&count=100&continuationToken=
```

Liệt kê thư mục theo phân trang bằng con trỏ; truyền lại `continuationToken` được trả về để lấy trang tiếp theo, và
dừng khi nó là null. Dùng con trỏ thay vì offset vì store phân trang theo token: offset sẽ
quét lại từ đầu ở mỗi trang. Mỗi người dùng trong trang mang `phone` và `phoneNumberConfirmed`.

### Những người dùng nào tồn tại {#which-users-exist}

```
POST /api/v1/profile/exists
Content-Type: application/json

{ "userIds": [ "a", "b", "c" ] }
```

Trả về tập con các id tồn tại, cùng `truncated: true` khi request vượt giới hạn 500 id, để
bên gọi được biết lô của mình đã bị cắt bớt thay vì âm thầm chỉ được trả lời về 500 trong số 600 id. Dùng để
đối chiếu một tập id với tập id của hệ thống khác.

### Trạng thái MFA của nhiều người dùng {#mfa-status-for-many-users}

```
POST /api/v1/profile/mfa-status
Content-Type: application/json

{ "userIds": [ "a", "b", "c" ] }
```

Trả về `{ "statuses": { "a": true, "b": false }, "truncated": false }`: `true` nghĩa là người dùng có ít nhất một thông tin xác thực MFA; một lần thiết lập chưa hoàn tất không được tính. Giới hạn 500 id; `truncated: true` cho biết request đã bị cắt bớt. Dùng cho huy hiệu "dùng MFA" trên giao diện thư mục.

### Đặt mật khẩu {#set-a-password}

```
POST /api/v1/profile/{userId}/set-password
Content-Type: application/json

{ "password": "N3w!Password" }
```

Đường hỗ trợ cho người bị khóa khỏi tài khoản mà địa chỉ email không còn tới được họ nữa. Tuân theo
chính sách mật khẩu. Thu hồi mọi refresh token và xoay vòng security stamp: một lần đổi mật khẩu
mà để các phiên cũ tiếp tục chạy thì chưa hề thay đổi ai có thể hành động với tư cách người đó. Nó không chứng minh một
[địa chỉ mà thư mục đã đổi](scim#a-change-of-address): tài khoản như vậy vẫn đóng cho đến khi địa chỉ được chứng minh.

### Mở khóa người dùng {#unlock-a-user}

```
POST /api/v1/profile/{userId}/unlock
```

Xóa trạng thái khóa và bộ đếm số lần thất bại, cho phép người đó vào lại ngay thay vì đợi tới khi
thời hạn khóa tình cờ hết.

Đặt mật khẩu, mở khóa và cập nhật: một thay đổi trùng với một lần ghi khác vào tài khoản sẽ được áp dụng lại lên tài khoản ở trạng thái lúc đó, và trả về `409` `concurrent_update` nếu tài khoản cứ thay đổi liên tục. Việc đổi tổ chức hoặc vô hiệu hóa nhận phản hồi này thì các refresh token đã bị thu hồi rồi. Tương tự, việc đặt mật khẩu nhận phản hồi này thì các liên kết đặt lại mật khẩu của tài khoản đã bị hủy rồi: chúng bị hủy trước khi ghi, để một liên kết được mở trong lúc đó không thể thay mật khẩu. Một trường được gửi với đúng giá trị mà tài khoản có khi yêu cầu đọc nó sẽ giữ nguyên như lần ghi kia đã đặt, và `emailConfirmed: true` gửi cho một địa chỉ mà tài khoản đã được chuyển khỏi sẽ không được áp dụng (khi chính một thư mục đã chuyển nó, phản hồi là `409 confirmed_email_required`).

### Xóa người dùng {#delete-user}

```
DELETE /api/v1/profile/{userId}
```

Xóa người dùng, thu hồi mọi grant, và thu hồi cấp phát khỏi mọi ứng dụng downstream (theo khả năng tốt nhất).

### Xác nhận email {#confirm-email}

```
POST /api/v1/profile/confirm-email?token={token}
```

Đánh dấu địa chỉ là đã xác nhận, bằng token của một thư xác minh. Nó cũng mở tài khoản mà [một thư mục đã đổi địa chỉ](scim#a-change-of-address), giữ lại các phương thức đăng nhập của nó.

### Gửi email xác minh {#send-verification-email}

```
POST /api/v1/profile/{userId}/send-verification-email
```

Gửi qua thư liên kết xác nhận địa chỉ; `400 already_confirmed` khi địa chỉ đã được xác nhận. Liên kết trỏ đến endpoint công khai `/api/auth/confirm-email`, nên mở nó không mở được tài khoản mà [một thư mục đã đổi địa chỉ](scim#a-change-of-address).

### Liên kết danh tính bên ngoài {#link-external-identity}

```
POST /api/v1/profile/{userId}/identities
Content-Type: application/json

{
  "provider": "saml:acme-azure",
  "providerKey": "external-user-id",
  "displayName": "Acme Corp Azure AD"
}
```

### Hủy liên kết danh tính bên ngoài {#unlink-external-identity}

```
DELETE /api/v1/profile/{userId}/identities/{provider}/{externalUserId}
```

Hãy mã hóa URL `provider` và `externalUserId`: giá trị chứa `/` được gửi với `%2F`, còn giá trị chứa chính các ký tự `%2F` thì gửi với `%252F`. Chỉ liên kết nêu đúng người dùng này mới bị gỡ; câu trả lời là `204` dù có hay không có liên kết như vậy.

### Liệt kê tổ chức của một người dùng {#list-a-users-organizations}

```
GET /api/v1/profile/{userId}/organizations
```

Trả về `{ "items": [ { "organizationId", "slug", "name", "status", "roles", "groupRoles" } ] }`: mọi tổ chức mà người dùng có tư cách thành viên, ở bất kỳ trạng thái nào, trừ `removed`. `groupRoles`, tức các vai trò mà [nhóm SCIM](scim#groups) của người dùng mang lại, được bỏ ra khi rỗng. Một tư cách thành viên mà tổ chức không còn tồn tại sẽ bị bỏ qua.

### Mời người dùng {#invite-user}

```
POST /api/v1/profile/invite
Content-Type: application/json

{
  "email": "ada@acme.com",
  "firstName": "Ada",
  "lastName": "Lovelace",
  "locale": "en",
  "organizationId": "org_0123456789abcdef0123456789abcdef",
  "organizationRoles": ["Auditor"]
}
```

Chỉ `email` là bắt buộc. Tạo tài khoản (chưa xác nhận, chưa có mật khẩu dùng được) và gửi qua email một liên kết dùng một lần, có hiệu lực 7 ngày, tới `/accept-invite`. Với `organizationId` (id của tổ chức, không phải slug), lời mời là vào tổ chức đó: một tư cách thành viên `invited` được ghi với `organizationRoles`, chuyển sang `active` khi người được mời đặt mật khẩu. Email được soạn bằng `Accept-Language` đầu tiên trong yêu cầu của bạn mà thư viện có, nếu không thì bằng `locale`, và nếu không nữa thì bằng tiếng Anh. Xem [Tổ chức](organizations#inviting-people).

Trả về `200` với `{ "userId": "...", "email": "ada@acme.com" }` (địa chỉ viết thường). Lỗi là `{ "error", "error_description" }`:

| Trạng thái | `error` | Khi nào |
|---|---|---|
| 400 | `email_required` | thiếu `email` hoặc để trống |
| 400 | `invalid_email` | `email` không phải địa chỉ dùng được |
| 400 | `invalid_role` | một vai trò của tổ chức bắt đầu bằng `tenant:` hoặc `platform:` |
| 404 | `organization_not_found` | `organizationId` không trỏ tới tổ chức nào |
| 409 | `user_already_exists` | địa chỉ đã có tài khoản |

### Gửi lại lời mời {#resend-invite}

```
POST /api/v1/profile/{userId}/resend-invite
```

Tạo một liên kết mới và gửi đi. Trả về `200` với `{ "sent": true }`. `404 user_not_found` với người dùng không rõ, `400 already_accepted` sau khi địa chỉ đã được xác nhận (hãy dùng đặt lại mật khẩu; thư này chỉ được gửi cho tài khoản có mật khẩu), và `502 invite_email_failed` khi không thể gửi email. Chừng nào [việc đổi địa chỉ](scim#a-change-of-address) của một thư mục chưa được chứng minh thì không có `already_accepted`, dù đã xác nhận hay chưa: những gì tài khoản có bị gỡ và liên kết được gửi đến địa chỉ mới. Khi không mật khẩu nào đăng nhập được ở địa chỉ đó, vì tên miền của nó được định tuyến đến một kết nối công ty hoặc một [quy tắc đăng nhập](organizations#sign-in-rules) loại mật khẩu ra, thay vào đó phản hồi là `409 address_confirmation_required` và không có gì bị gỡ: hãy [xác nhận địa chỉ](scim#what-an-administrator-can-do) (`PUT /api/v1/profile` với `emailConfirmed: true` và địa chỉ đó trong `email`). Mọi tài khoản chưa được xác nhận đều nhận cùng phản hồi đó khi một quy tắc đăng nhập trên tên miền của địa chỉ loại mật khẩu ra: không có gì bị gỡ và không thư nào được gửi. Khi một đăng nhập công ty đã tạo một tài khoản thứ hai cho cùng một người, hãy gộp hai tài khoản. Lấy `provider` và `providerKey` mà tài khoản thứ hai liệt kê trong `externalLogins`, thêm chúng vào tài khoản thứ nhất bằng [Liên kết danh tính bên ngoài](#link-external-identity), và xác nhận địa chỉ của tài khoản thứ nhất nếu địa chỉ đó vẫn chưa được chứng minh. Sau đó đăng nhập công ty mở tài khoản thứ nhất, và có thể xóa tài khoản thứ hai. Khi địa chỉ chưa từng được xác nhận và tài khoản chưa ghi nhận lần chấp nhận nào cho địa chỉ hiện tại, mật khẩu, đăng nhập bên ngoài, yếu tố thứ hai, phiên và grant của tài khoản (trừ các liên kết mật khẩu và liên kết mời đã gửi) sẽ bị xóa trước. Tài khoản từ bản trước mà vẫn chưa xác nhận thì không có ghi nhận này, trừ khi một lần đăng nhập qua kết nối được tin cậy đã ghi nhận kể từ khi nâng cấp; cho đến lúc đó, trong số này có tài khoản đã chấp nhận lời mời trên v0.32.0 chỉ bằng cách đăng nhập qua một kết nối: gửi lại sẽ bắt đầu tài khoản lại từ đầu, và người đó chấp nhận lại từ thư. Xem [Tổ chức](organizations).

## Quản lý MFA {#mfa-management}

### Lấy trạng thái MFA {#get-mfa-status}

```
GET /api/v1/profile/{userId}/mfa
```

Trả về trạng thái MFA và các phương thức đã đăng ký của một người dùng.

### Đặt lại toàn bộ MFA {#reset-all-mfa}

```
DELETE /api/v1/profile/{userId}/mfa
```

Gỡ mọi thông tin xác thực MFA và đặt `MfaEnabled=false`. Người dùng sẽ cần đăng ký lại nếu được yêu cầu.

### Gỡ một thông tin xác thực MFA cụ thể {#remove-specific-mfa-credential}

```
DELETE /api/v1/profile/{userId}/mfa/{credentialId}
```

Gỡ một thông tin xác thực MFA cụ thể (ví dụ một ứng dụng xác thực bị mất). Nếu phương thức chính cuối cùng bị gỡ, MFA sẽ bị tắt.

## SSO Provider {#sso-providers}

### SAML Provider {#saml-providers}

```
POST   /api/v1/saml/connections                    # Create
GET    /api/v1/saml/connections/{connectionId}     # Get one
PUT    /api/v1/saml/connections/{connectionId}     # Update (partial: only supplied fields change)
DELETE /api/v1/saml/connections/{connectionId}     # Delete
```

Thao tác tạo yêu cầu `connectionName`, `entityId`, và **đúng một trong hai** `metadataLocation` (một URL metadata) hoặc `metadataXml` (metadata của IdP được dán vào, cho các IdP không có URL metadata, nó được kiểm tra cú pháp và thu gọn khi lưu). Tùy chọn: `nameIdFormat` (bỏ trống để dùng mặc định emailAddress, `"none"` để bỏ NameIDPolicy, khuyến nghị cho ADFS, hoặc một URN định dạng NameID), `signAuthnRequests`, `iconUrl`, `allowedDomains`, `disableJitProvisioning`, `organizationId`, `allowUnstatedAuthTime` (mặc định `false`, cũng được chấp nhận khi cập nhật, xem [provider không cho biết đã xác thực người dùng khi nào](auth-api#a-provider-that-does-not-say-when-it-authenticated-the-user)). Mỗi kết nối nhận một cặp khóa SP do máy chủ sinh ra; nó không bao giờ được API trả về. Xem [SAML](saml) để biết chi tiết.

`organizationId` giới hạn kết nối trong một [tổ chức](organizations): kết nối chỉ được đưa ra khi tổ chức đó được chọn, `allowedDomains` của nó chỉ được so khớp bên trong tổ chức đó (và *không* được ghi vào chỉ mục tên miền SSO toàn tenant), và mọi người đăng nhập qua kết nối đó đều trở thành thành viên của tổ chức. Bỏ trống hoặc `null` = một kết nối cấp tenant. Một tổ chức không tồn tại sẽ trả `400 unknown_organization`. Khi cập nhật, `null` (trường vắng mặt) giữ nguyên phạm vi, `""` đưa kết nối trở về cấp tenant, và cả hai chiều đều ghi lại chỉ mục tên miền tương ứng. Xem [Kết nối theo phạm vi tổ chức](self-service-sso#organisation-scoped-connections).

### OIDC Provider {#oidc-providers}

```
POST   /api/v1/oidc/connections                    # Create
GET    /api/v1/oidc/connections/{connectionId}     # Get one
PUT    /api/v1/oidc/connections/{connectionId}     # Update allowUnstatedAuthTime
DELETE /api/v1/oidc/connections/{connectionId}     # Delete
```

Thao tác tạo yêu cầu `connectionName`, `metadataLocation`, `clientId`, `clientSecret`, `redirectUrl`. Tùy chọn: `iconUrl`, `allowedDomains`, `passthroughParams`, `organizationId` (cùng ý nghĩa như trên kết nối SAML ở trên), `allowUnstatedAuthTime` (mặc định `false`). Client secret được bảo vệ khi lưu trữ và không bao giờ được trả về. Route cập nhật chỉ nhận `allowUnstatedAuthTime`: trường mà nó không biết sẽ bị bỏ qua, như ở route cập nhật SAML, và trường bị bỏ trống giữ nguyên. Xem [Liên kết OIDC](oidc-federation).

Một kết nối SAML hoặc OIDC **cấp tenant** cũng nhận `registrationDomains`, một danh sách miền email: khi đăng ký, địa chỉ thuộc một trong số đó (hoặc một miền con) được hướng tới kết nối này bằng `409 sso_required` và một `redirectUrl` mang địa chỉ dưới dạng `loginHint`. Nhờ vậy, một chính sách như `["acme.com", "acme.co.uk"]` trở thành cấu hình. Mỗi mục được cắt khoảng trắng, chuyển thành chữ thường và loại trùng, và phải là một miền đơn thuần (`400 invalid_domain`). Nó được đặt khi tạo, được thay thế khi cập nhật nếu có cung cấp (bỏ qua thì giữ nguyên) và được đọc lại dưới dạng `registrationDomains`. Danh sách của kết nối OIDC được cố định khi tạo: route cập nhật của nó chỉ nhận `allowUnstatedAuthTime`. Kết nối riêng của tổ chức không thể mang miền nào: `400 invalid_request`. Khác với `allowedDomains`, nó không bao giờ từ chối đăng nhập bằng mật khẩu; xem [Miền đăng ký](organizations#registration-domains).

### Tên miền SSO {#sso-domains}

```
GET    /api/v1/sso/domains                 # List all
```

## Client {#clients}

Quản lý OAuth client lúc chạy. Mọi route đều yêu cầu policy `IdentityAdmin` (scope quản trị).

```
GET    /api/v1/clients              # List all clients
GET    /api/v1/clients/{clientId}   # Get one client
POST   /api/v1/clients              # Create a client
PUT    /api/v1/clients/{clientId}   # Update a client
DELETE /api/v1/clients/{clientId}   # Delete a client
```

### Tạo / cập nhật client {#create--update-client}

```
POST /api/v1/clients
Content-Type: application/json

{
  "clientId": "my-app",
  "clientName": "My Application",
  "allowedGrantTypes": ["authorization_code"],
  "redirectUris": ["https://app.example.com/callback"],
  "allowedScopes": ["openid", "profile", "email"]
}
```

`POST` trả `409` nếu client đã tồn tại. `PUT` cập nhật một client hiện có (`404` nếu không tìm thấy); khi cập nhật, chỉ các scope mới được thêm vào mới bị kiểm tra leo thang quyền.

Lưu ý:

- **Hash của secret không bao giờ được trả về.** `clientSecretHashes` bị loại khỏi mọi phản hồi (list, get, create, update). Khi cập nhật, bỏ trống `clientSecretHashes` sẽ giữ nguyên secret đã lưu; cung cấp hash mới sẽ xoay vòng nó.
- **Không thể cấp scope quản trị cho một client.** Yêu cầu `AdminApi:Scope` (mặc định `authagonal-admin`) trong `allowedScopes` trả `403 forbidden_scope`, không client nào được giữ scope quản trị, nếu không một client `client_credentials` có thể tạo admin token vô thời hạn.
- Thêm các scope mà bên gọi không được phép cấp sẽ trả `403`.
- **`brandingSet`** nêu tên [bộ thương hiệu](#branding-sets) mà các trang đăng nhập của client mang. Với `PUT`, bỏ trường này thì giá trị đã lưu được giữ, còn `null` hoặc `""` sẽ xóa giá trị. Tên không thuộc bộ nào bị từ chối với `400 invalid_request`. Việc kiểm tra chỉ diễn ra khi request gửi trường này, nên một client có bộ đã bị xóa vẫn sửa được. Một `PUT` gửi lại toàn bộ bản ghi thì cũng gửi trường này.

## Scope {#scopes}

Quản lý OAuth scope tùy chỉnh lúc chạy. Xem [OAuth Scope](scopes) để biết đầy đủ mô hình scope.

```
GET    /api/v1/scopes           # List all scopes
GET    /api/v1/scopes/{name}    # Get one scope
POST   /api/v1/scopes           # Create a scope
PUT    /api/v1/scopes/{name}    # Update a scope (only supplied fields change)
DELETE /api/v1/scopes/{name}    # Delete a scope
```

```
POST /api/v1/scopes
Content-Type: application/json

{
  "name": "billing.read",
  "displayName": "Billing, read-only",
  "description": "View invoices and payment history",
  "userClaims": ["billing_plan"]
}
```

Trả `201` khi tạo (`409` nếu scope đã tồn tại), JSON của scope khi get/update, và `204` khi xóa.

## Bộ thương hiệu {#branding-sets}

Quản lý các [bộ thương hiệu](branding#branding-sets) khi đang chạy. Mọi route yêu cầu policy `IdentityAdmin`. Thay đổi có hiệu lực ở trang đăng nhập được phục vụ kế tiếp.

```
GET    /api/v1/branding-sets           # List all sets
GET    /api/v1/branding-sets/{name}    # Get one set
POST   /api/v1/branding-sets           # Create a set
PUT    /api/v1/branding-sets/{name}    # Replace a set's branding
DELETE /api/v1/branding-sets/{name}    # Delete a set
```

```
POST /api/v1/branding-sets
Content-Type: application/json

{
  "name": "reader",
  "branding": { "appName": "Reader", "primaryColor": "#0f766e" }
}
```

Một bộ được trả về như sau:

```json
{
  "name": "reader",
  "branding": { "appName": "Reader", "primaryColor": "#0f766e" },
  "createdAt": "2026-01-15T09:30:00+00:00",
  "updatedAt": "2026-01-15T09:30:00+00:00"
}
```

| Route | Thành công | Lỗi |
|---|---|---|
| `GET /` | `200` `{ "brandingSets": [ ... ] }` | |
| `GET /{name}` | `200`, bộ | `404` |
| `POST /` | `201`, bộ, kèm header `Location` | `400 invalid_request`, `409 branding_set_exists` |
| `PUT /{name}` | `200`, bộ | `404`, `400 invalid_request` |
| `DELETE /{name}` | `204` | `404` |

- `name` gồm 1 đến 64 chữ cái ASCII, chữ số, `-`, `_` và `.`, bắt đầu bằng chữ cái hoặc chữ số, và phân biệt hoa thường.
- `branding` là một đối tượng JSON theo [cấu trúc của `branding.json`](branding#options). `PUT` nhận `{ "branding": { ... } }` và thay thế toàn bộ tài liệu.
- `branding` dài tối đa 32.000 ký tự JSON. Dài hơn sẽ nhận `400 invalid_request`, và `error_description` nêu giới hạn.
- `400 invalid_request` dành cho tên không hợp lệ, `branding` không phải đối tượng, hoặc một khóa đã biết có giá trị sai kiểu, khi đó `error_description` nêu tên khóa. Các khóa khác được lưu và không có tác dụng.
- Có thể xóa một bộ khi vẫn còn client nêu tên nó. Các trang của chúng quay về thương hiệu của tenant.
- Host không đăng ký `IBrandingSetStore` nào sẽ trả `501 not_supported` trên cả năm route, và từ chối `brandingSet` của client với `400 invalid_request`.

## Ứng dụng cấp phát {#provisioning-apps}

Quản lý các đích cấp phát downstream lúc chạy. Mọi route đều yêu cầu policy `IdentityAdmin`.

```
GET    /api/v1/provisioning/apps               # List apps (also returns the configured limit)
POST   /api/v1/provisioning/apps               # Create an app
PUT    /api/v1/provisioning/apps/{appId}       # Update an app
DELETE /api/v1/provisioning/apps/{appId}       # Delete an app
POST   /api/v1/provisioning/apps/{appId}/test  # Send a test /try call to the app's callback
```

### Tạo / cập nhật ứng dụng cấp phát {#create--update-provisioning-app}

```
POST /api/v1/provisioning/apps
Content-Type: application/json

{
  "name": "Backend",
  "callbackUrl": "https://api.example.com/provisioning",
  "apiKey": "secret-api-key",
  "tryTimeoutSeconds": 30,
  "receiveGroups": false
}
```

- `name` và `callbackUrl` là bắt buộc; `callbackUrl` phải là một URL `http(s)` tuyệt đối.
- `tryTimeoutSeconds` bị kẹp trong khoảng 5–300.
- **API key không bao giờ được trả về.** Phản hồi chỉ ra `hasApiKey` (một giá trị boolean) thay vì chính khóa. Khi cập nhật, bỏ trống `apiKey` giữ nguyên nó, chuỗi rỗng xóa nó, và một giá trị sẽ thay thế nó.
- Việc tạo chịu một hạn mức có thể cấu hình cho mỗi bản triển khai (`IProvisioningAppQuota`); vượt hạn mức sẽ trả `400 provisioning_app_limit`. Phản hồi danh sách bao gồm `limit` hiện tại.
- `receiveGroups` gửi cho ứng dụng [callback nhóm](provisioning#group-callbacks). Mặc định `false`; một lần cập nhật bỏ trống nó thì giữ nguyên giá trị. Mỗi ứng dụng được liệt kê đều hiển thị nó.

### Kiểm thử ứng dụng cấp phát {#test-a-provisioning-app}

```
POST /api/v1/provisioning/apps/{appId}/test
```

Gửi một `POST {callbackUrl}/try` giả lập với payload mẫu (kèm API key của ứng dụng dưới dạng bearer token nếu có đặt) và trả về `{ success, statusCode, body }` để bạn có thể kiểm tra kết nối từ giao diện quản trị.

## Vai trò {#roles}

### Liệt kê vai trò {#list-roles}

```
GET /api/v1/roles
```

### Lấy vai trò {#get-role}

```
GET /api/v1/roles/{roleId}
```

### Tạo vai trò {#create-role}

```
POST /api/v1/roles
Content-Type: application/json

{
  "name": "admin",
  "description": "Administrator role"
}
```

### Cập nhật vai trò {#update-role}

```
PUT /api/v1/roles/{roleId}
Content-Type: application/json

{
  "name": "admin",
  "description": "Updated description"
}
```

### Xóa vai trò {#delete-role}

```
DELETE /api/v1/roles/{roleId}
```

### Gán vai trò cho người dùng {#assign-role-to-user}

```
POST /api/v1/roles/assign
Content-Type: application/json

{
  "userId": "user-id",
  "roleName": "admin"
}
```

Việc gán dựa trên **tên vai trò**, không phải id vai trò. Trả về danh sách vai trò đã cập nhật của người dùng.

### Bỏ gán vai trò khỏi người dùng {#unassign-role-from-user}

```
POST /api/v1/roles/unassign
Content-Type: application/json

{
  "userId": "user-id",
  "roleName": "admin"
}
```

### Lấy vai trò của người dùng {#get-users-roles}

```
GET /api/v1/roles/user/{userId}
```

### Người dùng có một vai trò {#users-in-a-role}

```
GET /api/v1/roles/{roleName}/users?maxResults=200
```

Chiều ngược lại của endpoint trên (ai đang giữ vai trò này), được trả lời từ một chỉ mục thành viên vai trò thay vì
đọc từng người dùng. Trả về `{ "roleName": "...", "members": [ { "userId", "email", "firstName",
"lastName", "roles" } ] }`; mỗi thành viên mang toàn bộ tập vai trò của họ, vì một bảng điều khiển liệt kê một
vai trò hầu như luôn muốn hiển thị các thành viên của nó còn có những vai trò gì khác.

Trả `404 role_not_found` cho vai trò không tồn tại, thay vì một danh sách rỗng: "không ai giữ vai trò này"
và "bạn gõ sai tên vai trò" là hai vấn đề khác nhau. Trả `501 not_supported` nếu store được cấu hình
không đánh chỉ mục thành viên vai trò, cũng vì lý do đó: một danh sách thành viên rỗng sẽ bị hiểu thành
"không ai quản trị thứ này".

Các tài khoản được ghi trước khi có chỉ mục sẽ vô hình với nó cho tới khi được đánh chỉ mục lại
(`IUserStore.ReindexUserAsync`, phương thức này upsert tư cách thành viên của người dùng mà không xóa bất kỳ mục nào).

## Tổ chức {#organizations}

Tổ chức, thành viên và miền email của chúng (xem [Tổ chức](organizations) để biết ý nghĩa). Lỗi có dạng `{ "error": "<code>", "error_description": "..." }` với trạng thái `400` (đầu vào không hợp lệ), `404` (không tìm thấy) hoặc `409` (xung đột).

Danh sách được phân trang bằng `?cursor={cursor}&limit={limit}`: `limit` bị giới hạn trong 1..200 (mặc định 50) và phản hồi là `{ "items": [...], "nextCursor": "..." }`, với `nextCursor` là null ở trang cuối. Hãy gửi lại `nextCursor` nguyên vẹn; một cursor mà danh sách không phát ra là `400 invalid_cursor`.

Một tổ chức có dạng `{ "id", "slug", "name", "brandingJson", "metadata", "enabled", "requireMembershipForTokens", "allowAutoMembership", "createdAt", "updatedAt", "domains", "signInRules" }`. `signInRules` là [quy tắc đăng nhập](#sign-in-rules) của tổ chức, là `null` khi không có; nó chỉ thay đổi qua các route này, không bao giờ qua một lần cập nhật. `domainsCheckedAt`, thời điểm [kiểm tra lại](organizations#re-checking-a-verified-domain) lần cuối tra cứu cùng lúc các miền khỏe mạnh không có ngày riêng, bị bỏ qua cho đến khi lần kiểm tra lại đặt nó; một lần cập nhật không thể thay đổi nó. Miền mà lần kiểm tra không hoàn tất trong lượt chạy đã đặt nó có `lastConfirmedAt` riêng khi dòng của tổ chức còn chỗ cho nó. `scim`, tức [cài đặt SCIM](#scim-settings) của tổ chức, được bỏ ra khi không có, và cũng chỉ thay đổi qua các route riêng của nó.

### Liệt kê tổ chức {#list-organizations}

```
GET /api/v1/organizations?cursor={cursor}&limit={limit}
```

`200`, sắp xếp theo id. `400 invalid_cursor`.

### Tạo tổ chức {#create-organization}

```
POST /api/v1/organizations
Content-Type: application/json

{
  "slug": "acme",
  "name": "Acme Corp",
  "brandingJson": "{\"appName\":\"Acme\",\"primaryColor\":\"#1a56db\"}",
  "enabled": true,
  "requireMembershipForTokens": true,
  "allowAutoMembership": false,
  "metadata": { "plan": "enterprise" }
}
```

`slug` và `name` là bắt buộc; phần còn lại là tùy chọn và giữ giá trị mặc định của tổ chức nếu bỏ qua. `brandingJson` là một chuỗi chứa đối tượng JSON. Trả về `201` cùng header `Location` và tổ chức; `id` của nó là `org_` theo sau là 32 chữ số thập lục phân.

| Trạng thái | `error` | Khi nào |
|---|---|---|
| 400 | `slug_required` | thiếu `slug` hoặc để trống |
| 400 | `slug_invalid` | `slug` không phải 1 đến 64 chữ thường, chữ số và dấu gạch ngang ở giữa |
| 400 | `name_required` | thiếu `name` hoặc để trống |
| 400 | `invalid_branding_json` | `brandingJson` không phải đối tượng JSON |
| 400 | `organization_too_large` | tổ chức, cùng với branding và metadata của nó, lớn hơn mức mà storage provider chứa được; không có gì được tạo |
| 409 | `slug_taken` | tổ chức khác đã có giá trị này làm slug hoặc id, kể cả khi tạo đồng thời |

### Lấy một tổ chức {#get-organization}

```
GET /api/v1/organizations/{idOrSlug}
```

`200`, tìm theo id trước rồi theo slug. `404 organization_not_found`.

### Cập nhật tổ chức {#update-organization}

```
PUT /api/v1/organizations/{id}
Content-Type: application/json

{ "name": "Acme Corporation", "enabled": true }
```

Mọi trường đều tùy chọn và chỉ thay đổi chính nó: `name`, `brandingJson`, `enabled`, `requireMembershipForTokens`, `allowAutoMembership` và `metadata` (được thay thế hoàn toàn; `{}` xóa mọi khóa trừ `legacyOrganizationId`, khóa do backfill ghi và tồn tại sau mọi lần thay thế). `slug` chỉ được chấp nhận để từ chối khi khác giá trị hiện có. Trả về `200` cùng tổ chức. `404 organization_not_found`, `400 slug_immutable`, `400 invalid_branding_json`, `400 organization_too_large` (tổ chức được giữ nguyên như trước).

### Xóa tổ chức {#delete-organization}

```
DELETE /api/v1/organizations/{id}
```

Xóa mọi tư cách thành viên rồi xóa tổ chức. Xóa một tổ chức cũng xóa các nhóm SCIM `organization:{orgId}` của nó và thu hồi các token SCIM theo phạm vi tổ chức của nó. `204`; `404 organization_not_found`.

### Liệt kê thành viên {#list-members}

```
GET /api/v1/organizations/{id}/members?cursor={cursor}&limit={limit}
```

Một trang, sắp xếp theo id người dùng, gồm `{ "organizationId", "userId", "email", "name", "status", "roles", "groupRoles", "scim", "createdAt", "updatedAt" }`; `email` và `name` lấy từ bản ghi người dùng và là null khi bản ghi không còn. `roles` là các vai trò mà API này đặt. `groupRoles` là các vai trò mà [nhóm SCIM](scim#groups) của thành viên mang lại, được bỏ ra khi rỗng. `scim` là `{ "userName", "refusedUserName", "externalId", "createdAccount", "roleNames", "turnedOff" }`, tức cách [thư mục](scim#members) của tổ chức gọi thành viên đó, được bỏ ra khi SCIM chưa từng liên kết tư cách thành viên này. Bên trong nó, `userName`, `refusedUserName`, `externalId` và `roleNames` được bỏ ra khi chưa đặt, còn `turnedOff` được bỏ ra khi là false. `turnedOff` là true khi thư mục đã gửi `active: false` cho một người chưa từng là thành viên và nó không thể đã đưa người đó vào. `404 organization_not_found`, `400 invalid_cursor`. Một tư cách thành viên [`removed`](organizations#granting-membership) không được liệt kê và không thể cập nhật (`404 membership_not_found`). Thêm người đó sẽ thay thế nó, và [gỡ](#remove-member) nó sẽ xóa trống `organizationId` của tài khoản nếu trường này trỏ tới tổ chức này.

### Thêm thành viên {#add-member}

```
POST /api/v1/organizations/{id}/members
Content-Type: application/json

{ "userId": "user-id", "status": "active", "roles": ["Auditor"] }
```

Chỉ định một người dùng đã có bằng `userId` (được kiểm tra trước) hoặc `email`. `status` là `invited`, `active` (mặc định) hoặc `suspended`; `roles` là tùy chọn. Trả về `201` cùng header `Location` và tư cách thành viên. Một vai trò là bất kỳ tên nào host dùng, chẳng hạn `Member`, `Administrator` hoặc `AccountOwner`; nó đi vào claim `roles` của thành viên và vượt qua phép kiểm tra của scope giới hạn theo vai trò tại `/connect/authorize` (xem [Scope giới hạn theo vai trò tại authorize](organizations#role-gated-scopes-at-authorize)).

| Trạng thái | `error` | Khi nào |
|---|---|---|
| 404 | `organization_not_found` | không có tổ chức đó |
| 404 | `user_not_found` | cả `userId` lẫn `email` đều không trỏ tới người dùng nào |
| 409 | `membership_exists` | người dùng đã là thành viên |
| 409 | `membership_changed` | tư cách thành viên đã thay đổi hoặc bị xóa trong lúc đang được ghi, và hiện không có tư cách thành viên nào; hãy gửi lại |
| 400 | `invalid_role` | một vai trò bắt đầu bằng `tenant:` hoặc `platform:` |
| 400 | `invalid_status` | `status` không phải một trong ba giá trị |

### Cập nhật thành viên {#update-member}

```
PUT /api/v1/organizations/{id}/members/{userId}
Content-Type: application/json

{ "status": "suspended", "roles": [] }
```

Cả hai trường đều tùy chọn. Trả về `200` cùng tư cách thành viên. `404 membership_not_found`, `400 invalid_status`, `400 invalid_role`, `409 membership_changed` (tư cách thành viên cứ thay đổi liên tục trong lúc bản cập nhật này đang được ghi; hãy gửi lại). Chỉ đổi vai trò sẽ kích hoạt `organization.member.roles_changed`, còn đổi trạng thái sẽ kích hoạt `organization.member.invited`, `organization.member.joined` hoặc `organization.member.suspended`, khi sự kiện được bật.

### Gỡ thành viên {#remove-member}

```
DELETE /api/v1/organizations/{id}/members/{userId}
```

`204`; `404 membership_not_found`. Người dùng cũng bị gỡ khỏi các nhóm SCIM của tổ chức; không có [callback nhóm](provisioning#group-callbacks) nào được gửi.

### Thêm miền {#add-domain}

```
POST /api/v1/organizations/{id}/domains
Content-Type: application/json

{ "domain": "acme.com" }
```

Đăng ký miền, chưa xác minh. Miền được chuyển thành chữ thường và cắt khoảng trắng trước, và phải là một tên đơn giản như `acme.com`. Trả về `201` cùng header `Location` và `{ "domain", "verified", "verifiedAt", "createdAt", "lastConfirmedAt", "firstMissedAt", "lastMissedAt", "missedChecks", "lapsedAt", "recordName", "recordValue" }`; hãy công bố một bản ghi TXT tại `recordName` với giá trị `recordValue` (xem [Xác minh miền](organizations#domain-verification)).

Để ghi nhận miền là đã xác minh ngay và không cần bằng chứng DNS (host có bằng chứng riêng hoặc đưa các miền đã xác minh từ hệ thống khác vào), thêm `"verified": true`:

```
POST /api/v1/organizations/{id}/domains
Content-Type: application/json

{ "domain": "acme.com", "verified": true }
```

`VerifiedAt` được đặt ngay lập tức, cho cả yêu cầu mới lẫn yêu cầu chưa xác minh đã có mà nếu không sẽ cho `409 domain_exists`; miền đã xác minh sẵn được trả về nguyên trạng. Phản hồi có cùng dạng `201`, với `verified: true`. Miền của một tổ chức khác vẫn trả về `409 domain_taken`, và nếu không có cờ này thì yêu cầu vẫn chưa được xác minh. Dòng kiểm toán là `organization.domain_added` (yêu cầu mới) hoặc `organization.domain_verified` (yêu cầu đã có); phần chi tiết kết thúc bằng `proof=none`. Yêu cầu được ghi nhận theo cách này không giữ mã xác minh, nên `recordValue` của nó là chuỗi rỗng: không có bản ghi nào cần công bố.

| Trạng thái | `error` | Khi nào |
|---|---|---|
| 404 | `organization_not_found` | không có tổ chức đó |
| 400 | `domain_invalid` | không phải tên miền đơn giản |
| 409 | `domain_exists` | tổ chức này đã đăng ký nó |
| 409 | `domain_taken` | tổ chức khác đã đăng ký, dù đã xác minh hay chưa |
| 400 | `organization_too_large` | tổ chức cùng với miền này lớn hơn mức mà storage provider chứa được |

### Xác minh miền {#verify-domain}

```
POST /api/v1/organizations/{id}/domains/{domain}/verify
```

Truy vấn bản ghi TXT. Trả về `200` cùng miền (`verified: true`), kể cả khi nó đã được xác minh; miền đã hết hiệu lực được truy vấn lại và trạng thái đó được gỡ. `404 organization_not_found`, `404 domain_not_found`, `400 organization_too_large`, `409 domain_taken`, và `409 verification_failed` khi bản ghi thiếu hoặc sai; `error_description` của nó nêu tên và giá trị cần công bố cùng những gì đã tìm thấy. Lệnh gọi cũng trả về `409 verification_failed` khi token của đăng ký không còn là token đã được tra cứu, chẳng hạn khi trong lúc đó miền bị xóa rồi thêm lại; tổ chức bị vô hiệu hóa hoặc bị xóa, hay miền bị xóa, trong khi `verify` đang chạy thì vẫn giữ nguyên như vậy.

### Gỡ miền {#remove-domain}

```
DELETE /api/v1/organizations/{id}/domains/{domain}
```

`204`. Thành viên không bị đụng tới. `404 organization_not_found`, `404 domain_not_found`, `400 organization_too_large`.

### Liệt kê sự kiện tổ chức {#list-organization-events}

```
GET /api/v1/organizations/{id}/events?cursor={cursor}&limit={limit}
```

Các [sự kiện tổ chức](organizations#organization-events) đã ghi của tổ chức, dưới dạng một trang sự kiện, **mới nhất trước**: ngược với thứ tự chúng được chốt vào event store và chuyển đi, không bao giờ sắp theo `occurredAt` hay `version`. Phân trang như [Liệt kê thành viên](#list-members) (`limit` bị chặn trong 1..200, mặc định 50; kết quả là `{ "items": [...], "nextCursor": "..." }`, với `nextCursor` là null ở trang cuối) và sau cùng cơ chế ủy quyền admin. Một phần tử là `{ "id", "type", "organizationId", "version", "occurredAt", "organization", "membership", "domain" }`, trong đó `type` là một trong mười loại sự kiện (`organization.created`, `organization.updated`, `organization.deleted`, `organization.member.invited`, `organization.member.joined`, `organization.member.suspended`, `organization.member.removed`, `organization.member.roles_changed`, `organization.domain.verified`, `organization.domain.removed`) còn `organization`, `membership` và `domain` được đặt theo đúng loại đó. Sự kiện đã chuyển được giữ trong `OrganizationEventOptions.Retention` (mặc định 30 ngày); sự kiện chưa chuyển được giữ cho đến khi chuyển. Một tổ chức đã bị xóa vẫn trả về các sự kiện đã ghi của nó, sự kiện `organization.deleted` đứng đầu (mới nhất trước), cho đến khi chúng bị dọn (một sự kiện đã chuyển bị dọn `Retention` sau `occurredAt` của nó); `organization_not_found` chỉ được trả về cho một id không có tổ chức, không có cursor và không có sự kiện. `organization`, `membership` và `domain` là `null` khi loại sự kiện không đặt giá trị nào, và chúng là các mô hình đã lưu, ở dạng camelCase, đúng như sink của host nhận được, không phải thân phản hồi của Admin API: `organization` của một sự kiện có `displayName` ở chỗ `GET /organizations/{id}` có `name`, và `domain` là `{ "domain", "verificationToken", "createdAt", "verifiedAt" }` ở chỗ domain của Admin API là `{ "domain", "verified", "verifiedAt", "createdAt", "recordName", "recordValue" }`.

| Trạng thái | `error` | Khi nào |
|---|---|---|
| 404 | `organization_not_found` | không có tổ chức như vậy, yêu cầu không có cursor và không có sự kiện nào được ghi cho id |
| 404 | `organization_events_not_enabled` | sự kiện tổ chức chưa được bật: host chưa gọi `AddAuthagonalOrganizationEvents` |
| 400 | `invalid_cursor` | một cursor mà danh sách không phát ra |

### Quy tắc đăng nhập {#sign-in-rules}

```
GET    /api/v1/organizations/{id}/sign-in-rules    # Show
PUT    /api/v1/organizations/{id}/sign-in-rules    # Set (replaces the whole rule)
DELETE /api/v1/organizations/{id}/sign-in-rules    # Clear
```

Thành viên của một tổ chức được dùng những phương thức nào, và từ những tenant Entra và miền được lưu trữ nào; quy tắc làm gì được mô tả ở [Quy tắc đăng nhập](organizations#sign-in-rules). Nội dung của `PUT` và phản hồi của `GET` và `PUT`:

```json
{
  "methods": ["password", "entra"],
  "tenantPins": { "entra": ["a-tenant-guid"] },
  "hostedDomainPins": ["google"]
}
```

`methods` liệt kê `password`, `passkey` và các id kết nối (cấp tenant hoặc riêng của tổ chức); `tenantPins` gán một id kết nối trong `methods` cho các id tenant Entra của nó; `hostedDomainPins` liệt kê các id kết nối trong `methods`. Cả hai pin đều tùy chọn và mặc định là rỗng. `PUT` cắt khoảng trắng từng giá trị, loại các giá trị lặp và trả về `200` cùng quy tắc đã lưu. `GET` trả về `404 sign_in_rules_not_found` khi tổ chức chưa có quy tắc nào (`GET` của chính tổ chức hiển thị `signInRules` là `null`), còn `DELETE` trả về `204` và là idempotent. Mỗi lần ghi được kiểm toán là `organization.sign_in_rules_set` hoặc `organization.sign_in_rules_cleared` và có hiệu lực ngay trên instance đã xử lý nó.

| Trạng thái | `error` | Khi nào |
|---|---|---|
| 404 | `organization_not_found` | không có tổ chức như vậy |
| 400 | `invalid_sign_in_rules` | `PUT` không có nội dung |
| 400 | `methods_required` | `methods` rỗng |
| 400 | `unknown_method` | một phương thức không phải `password`, không phải `passkey` và không phải kết nối mà tổ chức này được dùng |
| 400 | `invalid_pin` | một pin nêu tên kết nối không có trong `methods` hoặc không phải OIDC |
| 400 | `sign_in_rules_too_large` | quy tắc chiếm hơn 30.000 ký tự JSON |
| 400 | `invalid_tenant_id` | một id tenant rỗng, hoặc một kết nối trong `tenantPins` không liệt kê id nào |

### Cài đặt SCIM {#scim-settings}

```
GET    /api/v1/organizations/{id}/scim    # Show
PUT    /api/v1/organizations/{id}/scim    # Set (replaces all the settings)
DELETE /api/v1/organizations/{id}/scim    # Clear
```

Những gì [thư mục SCIM](scim#organization-scoped-scim) của một tổ chức cần: các tenant của nó tại [issuer bên ngoài](scim#external-issuers) và các tên vai trò của nó. Nội dung của `PUT` và phản hồi của `GET` và `PUT`:

```json
{
  "externalTenants": [{ "issuer": "entra-v1", "tenantId": "a-tenant-guid" }],
  "roleMap": { "OrgAdmin": ["Administrator"], "User": ["Member"] },
  "defaultRole": "Member",
  "groupRoles": { "Billing team": ["Auditor"] }
}
```

Mọi thành phần đều tùy chọn, và thành phần nào không được đặt thì không có trong phản hồi. `issuer` là `Name` của một issuer đã được cấu hình. `DELETE` trả về `204` và là idempotent. Một thay đổi có hiệu lực ở request SCIM kế tiếp trên mọi instance, và `PUT` cùng `DELETE` tính lại vai trò nhóm của các thành viên. Các lần ghi được kiểm toán là `organization.scim_settings_set` và `organization.scim_settings_cleared`.

| Trạng thái | `error` | Khi nào |
|---|---|---|
| 404 | `organization_not_found` | không có tổ chức như vậy |
| 404 | `scim_settings_not_found` | `GET`, và tổ chức chưa có cài đặt nào |
| 400 | `invalid_scim_settings` | `PUT` không có nội dung, hoặc có tên rỗng trong `roleMap` hay `groupRoles` |
| 400 | `unknown_issuer` | `issuer` không phải issuer đã được cấu hình |
| 400 | `invalid_tenant_id` | một `tenantId` rỗng |
| 400 | `invalid_role` | một vai trò rỗng |
| 400 | `role_reserved` | một vai trò bắt đầu bằng `tenant:` hoặc `platform:` |
| 400 | `scim_settings_too_large` | phần cài đặt chiếm hơn 30.000 ký tự JSON |
| 409 | `scim_tenant_taken` | một tổ chức khác đang nắm giữ tenant đó của issuer đó (so sánh không phân biệt hoa thường) |

### Tạo tổ chức bằng backfill {#backfill-organizations}

```
POST /api/v1/organizations/backfill
Content-Type: application/json

{ "dryRun": true }
```

Tạo tổ chức và tư cách thành viên từ `OrganizationId` cũ của người dùng. `dryRun` mặc định là true, có hay không có thân, và khi đó không ghi gì. Trả về `200` với `{ "dryRun", "organizationsCreated", "membershipsCreated", "usersSkipped", "organizations": [ { "legacyValue", "slug", "users" } ], "truncated" }`. Xem [Backfill](organizations#backfill).

## SCIM token {#scim-tokens}

### Tạo token {#generate-token}

```
POST /api/v1/scim/tokens
Content-Type: application/json

{
  "clientId": "client-id",
  "description": "Entra provisioning",
  "expiresInDays": 365
}
```

`description` và `expiresInDays` là tùy chọn (bỏ `expiresInDays` để có token không hết hạn). Trả về token thô một lần duy nhất. Hãy lưu giữ nó an toàn, không thể lấy lại token này.

`organizationId` là tùy chọn và gắn nhãn cho mọi người dùng mà token tạo ra (xem [Tổ chức](organizations#membership-from-a-scim-token)). Nó phải trỏ tới một tổ chức đã có: nếu không kết quả là `400 unknown_organization`, và giá trị sai định dạng cho `400 invalid_request`.

`"organizationScoped": true` giới hạn token trong tổ chức đó: xem [SCIM theo phạm vi tổ chức](scim#organization-scoped-scim). Không có `organizationId` thì kết quả là `400 invalid_request`.

### Liệt kê token {#list-tokens}

```
GET /api/v1/scim/tokens?clientId=client-id
```

Trả về metadata của token (ID, ngày tạo) mà không kèm giá trị token thô. Mỗi token đều hiển thị `organizationScoped`, là `true` hoặc `false`.

### Thu hồi token {#revoke-token}

```
DELETE /api/v1/scim/tokens/{tokenId}?clientId=client-id
```

## Token {#tokens}

### Mạo danh người dùng {#impersonate-user}

```
POST /api/v1/token?clientId=client-id&userId=user-id&scopes=openid%20profile
```

Phát hành token (access, refresh, và id token khi có yêu cầu `openid`) thay mặt một người dùng mà không cần thông tin xác thực của họ. Hữu ích cho kiểm thử và hỗ trợ. Tham số được truyền dưới dạng query string.

| Tham số truy vấn | Bắt buộc | Mô tả |
|---|---|---|
| `clientId` | Có | Client mà token được phát hành cho. Thời gian sống của token lấy từ cấu hình của client này. |
| `userId` | Có | Người dùng cần mạo danh. |
| `scopes` | Không | Danh sách scope **phân cách bằng dấu cách** (mã hóa URL cho dấu cách). Mặc định là `AllowedScopes` của client khi bỏ trống. |

Hạn chế:

- Scope bị giới hạn trong `AllowedScopes` của client, yêu cầu bất kỳ scope nào mà chính client không thể yêu cầu sẽ trả `400 invalid_scope`.
- Scope quản trị (`AdminApi:Scope`, mặc định `authagonal-admin`) **không thể** được phát hành qua endpoint này; yêu cầu nó sẽ trả `403 forbidden_scope`. Điều này ngăn một admin token (có thể có thời hạn) tạo ra admin access/refresh token sống lâu.
- Request không xác định được tổ chức sẽ trả về `400 access_denied` hoặc `400 account_selection_required`.

Phản hồi là một token response tiêu chuẩn với `access_token`, `refresh_token`, `id_token` tùy chọn, `expires_in`, và `scope` đã được cấp (phân cách bằng dấu cách).
