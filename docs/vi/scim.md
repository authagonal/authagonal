---
layout: default
title: Cấp phát SCIM 2.0
nav_order: 13
locale: vi
---

# Cấp phát SCIM 2.0

Authagonal hỗ trợ SCIM 2.0 (System for Cross-domain Identity Management) để tự động cấp phát người dùng từ các identity provider doanh nghiệp như Microsoft Entra ID, Okta và OneLogin.

## Tổng quan {#overview}

SCIM là một giao thức cấp phát chiều vào: identity provider của bạn đẩy các thay đổi về người dùng và nhóm tới Authagonal. Nó bổ sung cho cơ chế cấp phát chiều ra TCC (Try-Confirm-Cancel) hiện có, vốn đẩy người dùng tới các ứng dụng downstream.

**Các thao tác được hỗ trợ:**
- CRUD người dùng (tạo, đọc, cập nhật, và xóa: vô hiệu hóa mềm, hoặc gỡ khỏi tổ chức trong [phạm vi tổ chức](#organization-scoped-scim))
- CRUD nhóm kèm quản lý thành viên
- Lọc (toán tử `eq` và `co` trên `userName`, `externalId`, `displayName`)
- Phân trang: dựa trên con trỏ (`cursor`/`nextCursor`) cho cả người dùng lẫn nhóm; `startIndex` vẫn được chấp nhận trên nhóm, và trên người dùng theo phạm vi tổ chức, nhưng không được công bố
- PATCH để cập nhật một phần (bao gồm vô hiệu hóa bằng `active=false`)
- Ánh xạ nhóm sang vai trò, được phân giải tại thời điểm phát hành token

**Không hỗ trợ:** thao tác hàng loạt, sắp xếp, ETag, quản lý mật khẩu qua SCIM.

Một token được giới hạn trong SCIM client của nó: một người dùng hoặc nhóm được tạo bởi một client thì vô hình (404) đối với mọi client khác. Thay vào đó, một thông tin xác thực [theo phạm vi tổ chức](#organization-scoped-scim) được giới hạn trong một tổ chức.

## Tạo SCIM token {#generating-a-scim-token}

Các endpoint SCIM được xác thực bằng Bearer token tĩnh, hoặc bằng token của một [issuer bên ngoài](#external-issuers). Tạo token qua Admin API:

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

Phản hồi chứa token thô **một lần duy nhất**. Token được lưu dưới dạng hash SHA-256 và không thể khôi phục sau này, nên hãy lưu giữ nó an toàn:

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

Bỏ `expiresInDays` (hoặc truyền `0`) để có token không hết hạn.

### Gắn tổ chức cho người dùng của một connector {#tagging-a-connectors-users-with-an-organization}

`organizationId` là tùy chọn. Khi được đặt, mọi người dùng được cấp phát qua token đó đều được ghi với
`OrganizationId` đó, giá trị này được phát ra dưới dạng claim `org_id` trên token của họ. SCIM không có cách nào để connector
cho biết nó đang đồng bộ cho khách hàng nào của bạn: SCIM lõi không định nghĩa thuộc tính tổ chức nào, và
enterprise extension chưa được hiện thực (xem *Hỗ trợ schema* bên dưới). Gắn giá trị này vào thông tin xác thực
giải quyết vấn đề mà không cần mỗi khách hàng một OAuth client.

Nếu bỏ trống, người dùng sẽ không được gắn tổ chức, đó cũng là cách mọi token hoạt động trước khi có tính năng này. Không có gì
được suy ra từ client id.

Hai quy tắc:

- **Chỉ khi tạo.** Một lượt đồng bộ sau đó qua một token được gắn tổ chức khác sẽ không gắn lại tổ chức cho tài khoản đang tồn tại.
- **Nó đi trước bước cấp phát.** Phản hồi `/try` của TCC chỉ điền tổ chức khi trường đó vẫn còn trống
  (xem [Cấp phát](provisioning.md)), nên ràng buộc tường minh trên thông tin xác thực sẽ được ưu tiên, và payload `/try`
  mang giá trị đã ràng buộc để ứng dụng downstream có thể biết lượt đồng bộ đến từ khách hàng nào.

Khi `organizationId` chỉ tới một [tổ chức](organizations) đang tồn tại, thao tác tạo cũng ghi một bản ghi thành viên `active` của tổ chức đó (không có vai trò) và ghi kiểm toán `scim.organization_member_added`, để người dùng sau đó không bị cổng kiểm tra thành viên của tổ chức từ chối cấp token. Một id không chỉ tới tổ chức nào sẽ chỉ là một nhãn `org_id` trần, giống những gì token được tạo trước khi có tổ chức làm. Giống như nhãn, bản ghi thành viên chỉ được ghi khi tạo.

> **Gắn tổ chức không phải là cô lập.** Quyền sở hữu được áp dụng theo từng **client**, không theo từng token. Hai token được cấp
> cho cùng một client là một danh tính với hai secret, và mỗi token đều có thể đọc, đổi tên, vô hiệu hóa và
> xóa những gì token kia đã tạo. Điều đó không sao khi một bên nắm giữ tất cả. Nếu các connector không tin cậy
> lẫn nhau, mỗi bên giữ token riêng, hãy cấp cho mỗi connector một client riêng và giữ các token ở phạm vi client.
> Token [phạm vi tổ chức](#organization-scoped-scim) chỉ cô lập các connector khi chúng thuộc các tổ chức khác nhau:
> hai token của cùng một tổ chức dùng chung mọi thành viên và nhóm, bất kể mỗi token được cấp cho client nào.

### Giới hạn những danh tính mà một connector được phép tạo {#bounding-which-identities-a-connector-may-create}

`allowedEmailDomains` là cơ chế kiểm soát duy nhất đối với việc thông tin xác thực SCIM có thể cấp phát **những** người dùng nào. Hãy đặt nó.

Bỏ trống sẽ tạo ra một token không bị giới hạn, và không giới hạn còn rộng hơn bạn tưởng. Người dùng do một token theo phạm vi client tạo ra
được ghi với `EmailConfirmed = true` (địa chỉ được coi là đã chứng minh kể từ thời điểm đó), nên một
connector không bị giới hạn có thể tạo `ceo@some-other-company.example` như một tài khoản đã được xác minh sẵn. Khi chủ sở hữu
thật sau này đăng nhập qua liên kết, một bản ghi chưa có external login nào sẽ được nhận làm của họ thay vì
bị từ chối, nên lần đăng nhập của họ gắn vào tài khoản đó; và vì `ScimProvisionedByClientId` vẫn ghi tên
connector đã tạo ra nó, connector đó giữ toàn quyền sở hữu đối tượng: nó có thể đọc hồ sơ, đổi
`userName`, vô hiệu hóa tài khoản (việc này thu hồi mọi grant), hoặc xóa nó, việc này xóa sạch passkey và
tư cách thành viên nhóm của người dùng, đồng thời đánh dấu tombstone cho bản ghi khiến connector hợp lệ của tên miền đó nhận 404 ở mọi
thao tác.

Một token bỏ trống trường này sẽ ghi một cảnh báo lúc tạo, kèm id của token.

Hãy cung cấp tên miền trần (`acme.example`, không phải `@acme.example`, và không phải một địa chỉ). Giá trị không bao giờ có thể khớp sẽ
bị từ chối thay vì được lưu, vì một giới hạn không cho phép gì trông giống hệt một connector bị cấu hình sai.

Người vận hành cũng có thể đặt giới hạn trong cấu hình:

```json
{
  "Scim": {
    "Clients": {
      "your-client-id": { "AllowedEmailDomains": ["acme.example"] }
    }
  }
}
```

Hai nguồn được **lấy giao**, và danh sách rỗng từ bất kỳ nguồn nào có nghĩa là "nguồn này không đặt giới hạn". Vì vậy cả hai
cùng rỗng là không giới hạn; chỉ một trong hai có giá trị thì tự nó được áp dụng; còn khi cả hai cùng được đặt, chỉ những tên miền có mặt trong cả hai mới
được phép: việc tạo token có thể thu hẹp giới hạn mà người vận hành đã cấu hình nhưng không bao giờ mở rộng được nó.
Nếu cả hai cùng được đặt mà không có tên miền chung nào, token không cho phép địa chỉ nào, và việc tạo một token như vậy bị từ chối
với `400 invalid_request`. (Sau khi giới hạn đã cấu hình thay đổi, token được tạo trước đó chỉ bị từ chối với mọi địa chỉ nếu nó có giới hạn riêng không chung tên miền nào với giới hạn mới; nếu không, token vẫn hoạt động, với các tên miền mà cả hai giới hạn cho phép, hoặc, khi chỉ một trong hai được đặt, với giới hạn đó.)

Được áp dụng như nhau trên tạo, `PUT` và `PATCH`, nên việc đổi tên không thể chuyển một tài khoản sang tên miền mà thông tin xác thực
không được phép cấp phát.

### Liệt kê token {#listing-tokens}

```http
GET /api/v1/scim/tokens?clientId=your-client-id
Authorization: Bearer {admin-token}
```

### Thu hồi token {#revoking-a-token}

```http
DELETE /api/v1/scim/tokens/{tokenId}?clientId=your-client-id
Authorization: Bearer {admin-token}
```

## Cấu hình identity provider {#configuring-your-identity-provider}

### Tenant URL {#tenant-url}

```
https://your-authagonal-instance/scim/v2
```

### Xác thực {#authentication}

Dùng **OAuth Bearer Token** với token đã tạo ở trên, hoặc chấp nhận token của chính identity provider ([Issuer bên ngoài](#external-issuers)).

### Microsoft Entra ID {#microsoft-entra-id}

1. Trong Azure portal, vào **Enterprise Applications** > ứng dụng của bạn > **Provisioning**
2. Đặt Provisioning Mode thành **Automatic**
3. Nhập Tenant URL: `https://your-instance/scim/v2`
4. Nhập Secret Token: token thô từ bước tạo token
5. Nhấn **Test Connection** để kiểm tra
6. Cấu hình ánh xạ thuộc tính (xem bên dưới)

### Okta {#okta}

1. Trong Okta admin console, vào **Applications** > ứng dụng của bạn > **Provisioning**
2. Bật **SCIM connector**
3. Đặt Base URL: `https://your-instance/scim/v2`
4. Đặt Authentication Mode: **HTTP Header**
5. Nhập Bearer token

### OneLogin {#onelogin}

1. Trong trang quản trị OneLogin, vào **Applications** > ứng dụng của bạn > **Provisioning**
2. Bật cấp phát
3. Đặt SCIM Base URL: `https://your-instance/scim/v2`
4. Đặt SCIM Bearer Token

## Các endpoint SCIM {#scim-endpoints}

| Phương thức | Đường dẫn | Mô tả |
|--------|------|-------------|
| GET | `/scim/v2/Users` | Liệt kê/lọc người dùng |
| GET | `/scim/v2/Users/{id}` | Lấy một người dùng |
| POST | `/scim/v2/Users` | Tạo người dùng |
| PUT | `/scim/v2/Users/{id}` | Thay thế người dùng |
| PATCH | `/scim/v2/Users/{id}` | Cập nhật một phần |
| DELETE | `/scim/v2/Users/{id}` | Tombstone (vô hiệu hóa; GET sau đó trả 404). Trong phạm vi tổ chức, gỡ thành viên |
| GET | `/scim/v2/Groups` | Liệt kê/lọc nhóm |
| GET | `/scim/v2/Groups/{id}` | Lấy một nhóm |
| POST | `/scim/v2/Groups` | Tạo nhóm |
| PUT | `/scim/v2/Groups/{id}` | Thay thế nhóm |
| PATCH | `/scim/v2/Groups/{id}` | Thêm/xóa thành viên |
| DELETE | `/scim/v2/Groups/{id}` | Xóa nhóm |
| GET | `/scim/v2/ServiceProviderConfig` | Khả năng hỗ trợ |
| GET | `/scim/v2/Schemas` | Định nghĩa schema |
| GET | `/scim/v2/ResourceTypes` | Loại tài nguyên |

Mọi endpoint cũng được ánh xạ không kèm đoạn `/v2` (ví dụ `/scim/Users`) cho các identity provider tự nối thêm đường dẫn của riêng chúng. Các endpoint discovery (`ServiceProviderConfig`, `Schemas`, `ResourceTypes`, cùng các base URL trần `/scim/` và `/scim/v2/`, vốn trả về ServiceProviderConfig) là ẩn danh; mọi endpoint còn lại đều yêu cầu SCIM Bearer token.

Các endpoint người dùng và nhóm bị giới hạn tốc độ ở 200 request mỗi phút cho mỗi SCIM client, hoặc cho mỗi tổ chức trong phạm vi tổ chức; request vượt mức nhận lỗi SCIM với status `429`.

## Ánh xạ thuộc tính {#attribute-mapping}

### Thuộc tính người dùng {#user-attributes}

| Thuộc tính SCIM | Trường Authagonal |
|---------------|------------------|
| `userName` | `Email` |
| `name.givenName` | `FirstName` |
| `name.familyName` | `LastName` |
| `displayName` | `FirstName LastName` |
| `emails[type eq "work"].value` | `Email` |
| `active` | `IsActive` |
| `externalId` | `ExternalId` |
| `preferredLanguage` (dự phòng bằng `locale`) | `Locale` |

### Thuộc tính nhóm {#group-attributes}

| Thuộc tính SCIM | Trường Authagonal |
|---------------|------------------|
| `displayName` | `DisplayName` |
| `externalId` | `ExternalId` |
| `members` | `MemberUserIds` |

### Hỗ trợ schema {#schema-support}

Chỉ `User` và `Group` của SCIM 2.0 lõi (RFC 7643). Các bảng ở trên là toàn bộ tập được hỗ trợ.

**Enterprise user extension chưa được hiện thực**, nên `employeeNumber`, `costCenter`, `organization`,
`division`, `department` và `manager` được chấp nhận và bỏ qua thay vì được lưu, như nhau trên tạo, thay thế và
PATCH. Entra và Okta ánh xạ một số thuộc tính này trong ánh xạ thuộc tính mặc định của chúng, nên một connector nguyên bản
không cần gỡ chúng ra. (Trước 0.27.0, một PATCH mang một trong các thuộc tính này bị từ chối TOÀN BỘ với
`400 invalidPath`, khiến mọi lượt đồng bộ tăng dần thất bại trong khi thao tác tạo vẫn thành công, và có thể khiến một
lệnh thu hồi cấp phát `active: false` bị kẹt lại vì một thuộc tính không liên quan.)

Sự nới lỏng này rất hẹp: một đường dẫn LÕI viết sai như `name.givenNam` vẫn trả `400` cho
token theo phạm vi client, và các thuộc tính chỉ đọc (`id`, `meta`, `groups`) vẫn bị từ chối theo `mutability`.

Một thao tác PATCH không có `path` sẽ áp dụng mọi thuộc tính ở trên mà `value` của nó nêu tên, kể cả `emails` (khi không có `userName`), `displayName` (khi không có cả `name.givenName` lẫn `name.familyName`) và các tên viết dưới dạng `name.givenName`. Một thuộc tính trong một giá trị như vậy mà server không biết, kể cả thuộc tính viết sai, bị bỏ qua: phần còn lại của giá trị vẫn được áp dụng và phản hồi là `200`. Còn một thuộc tính lõi viết sai hoặc không biết được nêu trong `path` thì được trả lời `400 invalidPath`, trừ trên người dùng dưới token theo phạm vi tổ chức, khi đó nó cũng bị bỏ qua. Trong một thao tác `add` không có `path`, một mục `emails` chỉ đổi địa chỉ của tài khoản khi nó là địa chỉ chính, có loại `work` hoặc không có loại; địa chỉ khác giữ nguyên địa chỉ hiện tại. Một giá trị `emails` không nêu địa chỉ nào (chuỗi hoặc mảng rỗng, hoặc các mục có `value` bị thiếu, là `null` hoặc rỗng) giữ nguyên địa chỉ, và phần còn lại của thao tác vẫn được áp dụng. Một thuộc tính chuỗi (`userName`, `externalId`, các phần của tên, `displayName`, `preferredLanguage`, `locale`) được gán giá trị không phải chuỗi, một `emails` không phải chuỗi cũng không phải mảng, một mục `emails` không phải đối tượng, và một mục `emails` có `value` thuộc kiểu khác, đều bị từ chối với 400 `invalidValue`, dù có `path` hay không. Riêng `null` thì khác: với `emails` hoặc một thuộc tính chuỗi, nó bị bỏ qua trong thao tác không có `path`, và bị từ chối với 400 khi một `path` nêu tên thuộc tính đó. `active` có giá trị `null` bị từ chối với 400 trong cả hai trường hợp. `members` của một nhóm chỉ được thay đổi bởi thao tác có `path` nêu tên nó, và ở đó một mục không phải đối tượng bị từ chối với 400 `invalidValue`.

Lưu ý rằng thuộc tính enterprise `organization` **không** trở thành `org_id` của người dùng. Giá trị đó được
khẳng định bởi chính identity provider của khách hàng, trong khi ràng buộc trên thông tin xác thực ở trên do
người vận hành đặt; hãy dùng `organizationId` trên token thay vào đó.

## Chi tiết hành vi {#behavior-details}

### Tạo người dùng {#user-creation}
- Người dùng được cấp phát qua SCIM được tạo với `EmailConfirmed = true` (chỉ SSO, không có mật khẩu).
- Trường `ScimProvisionedByClientId` ghi nhận SCIM client nào đã tạo người dùng.
- Nếu client có cấu hình `ProvisioningApps`, cấp phát TCC được kích hoạt tự động. Nếu bước cấp phát từ chối người dùng, thao tác tạo qua SCIM được hoàn tác và phản hồi là SCIM `400` với `scimType: invalidValue` cùng một thông điệp cố định (văn bản riêng của ứng dụng downstream cố ý không được trả lại cho SCIM client).
- Tạo một người dùng có `userName` hoặc `externalId` đã tồn tại sẽ trả xung đột SCIM `409`. Thay đổi email qua PUT hoặc PATCH cũng được kiểm tra xung đột theo cùng cách. Địa chỉ đã đổi còn phải được [chứng minh](#a-change-of-address) trước khi tài khoản mở lại.
- Chỉ mục `externalId` được ghi sau tài khoản. Yêu cầu bị dừng ở giữa được hoàn tất bằng cách gửi lại: `PUT` hoặc `PATCH` như thường lệ, và `POST` dù vẫn trả về `409` cho `userName`. Nếu một tài khoản khác lấy `externalId` đó trong khoảng giữa lần kiểm tra và lần ghi này, câu trả lời là `409` và tài khoản được trả về như trước, trước khi bất kỳ grant nào bị thu hồi, hook nào chạy hay mục kiểm toán nào được ghi. Yêu cầu không đổi `externalId` thì không bị từ chối vì nó: nếu dòng chỉ mục của nó đã mất và một tài khoản khác lấy đúng lúc đó, yêu cầu vẫn được thực hiện và chỉ mục vẫn thuộc về tài khoản kia. Một `PUT` hoặc `PATCH` khiến tài khoản ở trạng thái vô hiệu hóa sẽ thu hồi grant của nó, kể cả khi nó đã bị vô hiệu hóa từ trước. `GET` lọc theo `externalId eq` chỉ trả kết quả khi chỉ mục đó và tài khoản khớp nhau. Nếu một thứ khác ngoài SCIM đã đổi `externalId` của tài khoản (ví dụ chạy lại quá trình di chuyển dữ liệu), nó không tìm thấy gì, cả theo giá trị cũ lẫn giá trị mới, cho đến khi một `PUT` gửi giá trị mới, hoặc một `PATCH` bất kỳ, ghi chỉ mục.

### Vô hiệu hóa người dùng {#user-deactivation}
- `DELETE /scim/v2/Users/{id}` **đánh dấu tombstone** cho tài nguyên: nó vô hiệu hóa người dùng, giữ lại bản ghi cục bộ, và ghi `ScimDeletedAt`. Một `GET /scim/v2/Users/{id}` sau đó trả **404**, đúng như RFC 7644 §3.6 yêu cầu ("the service provider MUST return a 404 for all operations associated with the previously deleted resource"). Đừng xác nhận việc thu hồi cấp phát bằng cách đọc lại tài nguyên và chờ `active: false`. Lượt đọc trả 404, và đó là thành công.
- Bản ghi được giữ lại thay vì xóa hẳn để một người được tuyển lại có thể được tạo lại: tombstone giải phóng `userName`/`externalId` mà tài nguyên mới cần, trong khi tài khoản cục bộ, lịch sử kiểm toán và tư cách thành viên nhóm của nó vẫn còn.
- `PATCH` với `active = false` cũng vô hiệu hóa người dùng.
- Người dùng bị vô hiệu hóa không thể đăng nhập bằng mật khẩu, SAML hay OIDC.
- Mọi grant (refresh token, phiên) đều bị thu hồi khi vô hiệu hóa.
- Việc thu hồi cấp phát ở các ứng dụng downstream chỉ được kích hoạt bởi `DELETE`; vô hiệu hóa bằng `PATCH` thu hồi grant nhưng không động tới các ứng dụng downstream.
- Xóa chính tài khoản (API quản trị, dọn dẹp) sẽ gỡ các dòng chỉ mục `externalId` gắn với nó, để `externalId` có thể được dùng lại.

Việc tạo và vô hiệu hóa người dùng ở đây là của token theo phạm vi client. Với loại còn lại, xem [SCIM theo phạm vi tổ chức](#organization-scoped-scim).

### Lọc {#filtering}
Hỗ trợ đầy đủ ngữ pháp bộ lọc của RFC 7644 §3.4.2.2.

**Toán tử:** `eq`, `ne`, `co`, `sw`, `ew`, `gt`, `ge`, `lt`, `le`, và `pr` (tồn tại).
**Logic:** `and`, `or`, `not (...)`, có nhóm bằng dấu ngoặc. `and` có độ ưu tiên cao hơn `or`.
**Đường dẫn:** thuộc tính con (`name.givenName`), thuộc tính đa trị (`emails.value`), value path (`emails[type eq "work"].value`) và tên có tiền tố URN (`urn:ietf:params:scim:schemas:core:2.0:User:userName`).

```
userName eq "user@example.com"
userName sw "sales-" and active eq true
emails[type eq "work"].value co "@acme.com"
not (title pr)
meta.lastModified gt "2026-01-01T00:00:00Z"
```

Ngữ nghĩa tuân theo RFC: so sánh chuỗi không phân biệt hoa thường, một thuộc tính đa trị khớp khi bất kỳ phần tử nào khớp, và một thuộc tính vắng mặt khiến mọi phép so sánh đều sai trừ `ne`. Đầu vào không phải bộ lọc SCIM hợp lệ bị từ chối với `400` và `scimType: invalidFilter`, kèm tên vấn đề.

**Hiệu năng.** `userName eq` và `externalId eq` (các lượt tra cứu mà Entra và Okta gửi trước mỗi lần tạo hoặc cập nhật) được phân giải bằng tra cứu điểm có chỉ mục thay vì quét danh sách, nên chúng luôn nhanh bất kể số lượng người dùng. Mọi bộ lọc khác được đánh giá trong khi phân trang qua người dùng của client, có giới hạn: PII của người dùng được mã hóa khi lưu trữ và chỉ tìm kiếm được qua blind index, nên các điều kiện phong phú hơn không thể đẩy xuống tầng lưu trữ. Với phân trang bằng con trỏ, `totalResults` bị **bỏ qua** khi còn `nextCursor`, và là tổng chính xác khi `nextCursor` không còn. Xem phần Phân trang.

### Phân trang {#pagination}
Danh sách người dùng dùng **phân trang bằng con trỏ**. Mỗi trang của `GET /scim/v2/Users` trả về một thuộc tính `nextCursor` trong phản hồi danh sách; truyền lại nó dưới dạng `?cursor=` để lấy trang tiếp theo. Khi không còn `nextCursor`, danh sách đã đầy đủ. Kích thước trang được điều khiển bởi `count` (mặc định 100, tối đa 200).

Với token theo phạm vi client, yêu cầu `startIndex` lớn hơn 1 trên endpoint Users sẽ trả lỗi `400` hướng bạn sang phân trang bằng con trỏ; không hỗ trợ phân trang theo offset quá trang đầu tiên. `totalResults` bị **bỏ hoàn toàn** khi còn `nextCursor`, và chỉ mang tổng chính xác ở trang cuối cùng. Nó cố ý không báo kích thước của trang được trả về: một client đồng bộ từng đọc `totalResults`, thấy nó bằng số tài nguyên vừa nhận, rồi kết luận rằng nó đã có toàn bộ thư mục, và thế là âm thầm đọc thiếu dữ liệu của tenant. Hãy điều khiển vòng lặp bằng `nextCursor`, không bao giờ bằng `totalResults`, và coi `totalResults` vắng mặt là "chưa biết", không phải bằng không.

**Danh sách nhóm cũng được phân trang bằng con trỏ.** `GET /scim/v2/Groups` trả về `nextCursor` ở cả dạng có lọc
lẫn không lọc; hãy theo nó theo cùng cách. `startIndex` vẫn được chấp nhận trên Groups cho các client đã dùng
nó, nhưng **không được công bố** trong `ServiceProviderConfig` và không nên dựa vào: `pagination.index` là một
khẳng định về provider, không phải về một collection, và `/Users` không hỗ trợ nó, nên giá trị duy nhất
đúng ở mọi nơi là `false`. Hãy dùng con trỏ, vốn hoạt động trên cả hai.

Danh sách nhóm có lọc quét theo các cửa sổ có giới hạn thay vì nạp toàn bộ tenant, nên nó có thể trả về
một trang rỗng trong khi phía sau vẫn còn kết quả khớp. Khi đó nó trả về `nextCursor` và **bỏ**
`totalResults`: một trang rỗng kèm con trỏ nghĩa là "tiếp tục", còn một trang rỗng không có con trỏ nghĩa là tập
đã lọc thực sự rỗng. Đừng coi trang rỗng đầu tiên là điểm kết thúc của collection.

`count=0` trả về `totalResults` mà không có tài nguyên nào (RFC 7644 §3.4.2.4) trên cả hai collection, và `count`
âm bị từ chối với `400` thay vì bị kẹp giá trị.

### Thành viên nhóm qua PATCH {#group-membership-via-patch}
`PATCH /scim/v2/Groups/{id}` chấp nhận các dạng thay đổi thành viên mà các identity provider lớn thực sự gửi:

- **Thêm thành viên:** `op: "add"` với `path: "members"` và một mảng value gồm các đối tượng `{ "value": "user-id" }`. Phần tử trùng lặp bị bỏ qua.
- **Thay thế thành viên:** `op: "replace"` với `path: "members"` thay thế toàn bộ danh sách thành viên bằng mảng được cung cấp.
- **Xóa một thành viên cụ thể (mảng value):** `op: "remove"` với `path: "members"` và một mảng value gồm id các thành viên cần xóa (dạng mà Entra ID gửi).
- **Xóa một thành viên cụ thể (bộ lọc trong path):** `op: "remove"` với `path: 'members[value eq "user-id"]'`, id nằm trong bộ lọc của path và không có value (dạng mà Okta gửi khi thu hồi cấp phát).
- **Xóa mọi thành viên:** `op: "remove"` với `path: "members"` và không có value sẽ làm trống nhóm.

Giá trị `members` không phải là mảng sẽ bị từ chối với `400 invalidValue`.

Một `PUT` hoặc `PATCH` lên nhóm bị xóa trong khi yêu cầu đang được áp dụng trả về `404` và không làm nhóm xuất hiện lại.

### Ánh xạ nhóm sang vai trò {#group-to-role-mapping}
Tư cách thành viên trong một nhóm SCIM có thể cấp vai trò ứng dụng. Mỗi ánh xạ là một hàng cho mỗi cặp (nhóm, vai trò), và một nhóm có thể cấp nhiều vai trò. Chúng được phân giải tại **thời điểm phát hành token**: vai trò hiệu lực của người dùng là các vai trò được gán trực tiếp cộng với vai trò của mọi nhóm đã ánh xạ mà người đó thuộc về, nên việc thêm hoặc xóa thành viên nhóm có hiệu lực ở token kế tiếp mà không cần chạm vào bản ghi người dùng. Kho ánh xạ rỗng thì không có tác dụng gì.

Các ánh xạ được lưu bền vững qua `IScimGroupRoleMappingStore` (được hiện thực bởi storage provider Azure và AWS; nếu không thì một bản mặc định trong bộ nhớ được đăng ký) và được quản lý bởi giao diện quản trị của ứng dụng chủ, không phải qua chính SCIM API.

Tùy chọn thêm, một client bật `IncludeGroupsInTokens` cũng nhận tên hiển thị các nhóm SCIM của người dùng dưới dạng claim `groups` trong token được phát hành.

## SCIM theo phạm vi tổ chức {#organization-scoped-scim}

Một thông tin xác thực theo phạm vi tổ chức cấp phát cho một [tổ chức](organizations) duy nhất. Người dùng của nó là các thành viên của tổ chức đó, và các nhóm của nó thuộc về tổ chức đó. Ở những phần khác trên trang này, khi hai loại khác nhau, nội dung mô tả token theo phạm vi client.

### Phạm vi {#scope}

| Thông tin xác thực | Cách tạo ra | Bị giới hạn trong |
|---|---|---|
| Một token của thư viện có `organizationScoped` | `POST /api/v1/scim/tokens` | `organizationId` của nó |
| Một token từ một [issuer bên ngoài](#external-issuers) | identity provider ký nó | tổ chức nắm giữ tenant của nó |

```json
{ "clientId": "your-client-id", "organizationId": "org_acme", "organizationScoped": true }
```

- `organizationScoped` mà không có `organizationId` là `400 invalid_request`. Một `organizationId` không chỉ tới tổ chức nào là `400 unknown_organization`.
- Một token chỉ có `organizationId` thì **không** bị giới hạn phạm vi. Nó [gắn nhãn](#tagging-a-connectors-users-with-an-organization) cho những gì nó tạo ra và vẫn sở hữu theo client. Một token được tạo trước khi có `organizationScoped` thì không bị giới hạn phạm vi.
- Mỗi token được liệt kê đều hiển thị `organizationScoped`.
- Giá trị của một token giới hạn theo tổ chức bắt đầu bằng `authagonal_org_`, và một nút chạy v0.32.0 trở về trước trả lời token đó bằng `401`.

Cả hai loại thông tin xác thực đều thấy cùng các thành viên và cùng các nhóm của tổ chức mình, và không thấy gì của bất kỳ tổ chức nào khác. Một token theo phạm vi client không bao giờ thấy một tài khoản hay một nhóm do một token theo phạm vi tổ chức tạo ra.

Một token thư viện có giới hạn phạm vi vẫn có `clientId` của nó, nên `allowedEmailDomains` và `Scim:Clients:{clientId}:AllowedEmailDomains` của nó vẫn giới hạn `userName` và `email`: một `POST` nằm ngoài chúng là `400`, và một `PUT` hay `PATCH` không chuyển được địa chỉ ra ngoài chúng. Token của issuer bên ngoài không có giới hạn như vậy.

| Trạng thái | Khi nào |
|---|---|
| `401` | token không xác định, đã bị thu hồi hoặc đã hết hạn; client của nó không tồn tại hoặc bị vô hiệu hóa; tổ chức của nó không còn; một token bên ngoài không qua được một phép kiểm tra, hoặc không tổ chức nào nắm giữ tenant của nó |
| `403` | tổ chức bị vô hiệu hóa |
| `429` | hơn 200 request trong một phút cho một tổ chức, tính trên mọi thông tin xác thực của nó |
| `503` | không đọc được khóa của issuer hoặc một kho lưu trữ; `Retry-After: 30` |

### Issuer bên ngoài {#external-issuers}

Một identity provider có thể gửi access token của chính nó thay cho token của thư viện. Liệt kê các issuer mà bạn chấp nhận dưới `Scim:ExternalIssuers`. Cấu hình sau chấp nhận token v1 của Microsoft Entra:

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

Lấy các giá trị `Audiences` và `appid` từ một token mà thư mục của bạn gửi.

| Khóa | Ý nghĩa |
|---|---|
| `Name` | Bắt buộc, duy nhất không phân biệt hoa thường. Cài đặt của một tổ chức gọi issuer bằng tên này. |
| `MetadataAddress` | Bắt buộc. Địa chỉ `https` của tài liệu metadata OpenID nêu các khóa ký. |
| `Issuer` | Bắt buộc. Giá trị `iss` được mong đợi, chứa `{tenantid}` đúng một lần. |
| `Audiences` | Ít nhất một. Token phải mang một trong số đó. |
| `TenantClaim` | Claim chứa id tenant. Mặc định `tid`. |
| `RequiredClaims` | Các claim mà token phải mang, mỗi claim với một giá trị duy nhất được phép. |
| `AllowDelegatedTokens` | Mặc định `false`: token được cấp cho một người đã đăng nhập, dù là access token hay ID token, bị từ chối. |

Host không khởi động khi có một mục chưa đầy đủ hoặc một khóa viết sai dưới `Scim:ExternalIssuers`.

Một token được chấp nhận khi thỏa mãn tất cả các điều sau:

- nó được ký bằng một trong các khóa của issuer với `RS256`, `RS384`, `RS512`, `PS256`, `PS384`, `PS512`, `ES256`, `ES384` hoặc `ES512`;
- nó có `exp`, còn hạn, và mang một trong các `Audiences`;
- `iss` bằng `Issuer` với claim tenant của chính token đặt vào chỗ `{tenantid}`;
- trừ khi `AllowDelegatedTokens` được bật, nó không có `scp` và cho thấy nó là token của chính một ứng dụng: nó không có `nonce`, và hoặc nó ghi `idtyp: app`, hoặc nó nêu tên một client (`appid`, `azp` hoặc `client_id`) và `sub` của nó bị thiếu, chính là client đó, hoặc bằng `oid` của nó trong khi token không có claim `scope`. Với nhà cung cấp có token ứng dụng không khớp trường hợp nào, hãy bật `AllowDelegatedTokens` cùng với `RequiredClaims` mà chỉ token của ứng dụng mới có;
- mọi claim trong `RequiredClaims` đều khớp.

Hãy đặt `RequiredClaims`. Nếu không, bất kỳ ứng dụng nào lấy được một token như vậy cho một tenant mà một tổ chức nắm giữ đều được chấp nhận.

Các khóa ký được lưu đệm trong `Cache:OidcDiscoveryCacheMinutes`. Một key id không xác định sẽ khiến chúng được tải lại, tối đa một lần trong 30 giây. Nếu không tải được, các khóa đã lưu đệm tiếp tục được dùng trong tối đa 24 giờ.

### Cài đặt của tổ chức {#organization-settings}

Một tổ chức cho biết những tenant nào là của mình, và các tên trong thư mục của nó ánh xạ sang vai trò ra sao, tại `/api/v1/organizations/{id}/scim` ([Admin API](admin-api#scim-settings) có các route và mã lỗi):

```json
{
  "externalTenants": [{ "issuer": "entra-v1", "tenantId": "a-tenant-guid" }],
  "roleMap": { "OrgAdmin": ["Administrator"], "User": ["Member"] },
  "defaultRole": "Member",
  "groupRoles": { "Billing team": ["Auditor"] }
}
```

Một tenant của một issuer thuộc về một tổ chức. Một thay đổi có hiệu lực ở request SCIM kế tiếp trên mọi instance.

### Thành viên {#members}

- `GET /scim/v2/Users` liệt kê mọi thành viên của tổ chức, bất kể họ gia nhập bằng cách nào. `active` là `true` khi tư cách thành viên ở trạng thái `active` và tài khoản không bị đóng.
- Tư cách thành viên lưu cách thư mục gọi người đó, trong `scim`: `userName`, `externalId` và `createdAccount` (SCIM đã tạo tài khoản; một thư mục xóa người đó rồi tạo lại vẫn giữ giá trị này). [API thành viên](admin-api#list-members) hiển thị nó. `userName` trong SCIM là giá trị đó, nếu không có thì là email của tài khoản. `refusedUserName` là tên mà thư mục đã gửi nhưng không được áp dụng ([Thay đổi thông tin người](#changing-people)). Khi một yêu cầu đã thay đổi `roles` của người đó, `roleNames` lưu các tên mà thư mục đã gán: gỡ một tên chỉ lấy đi những gì không tên đã gán nào khác cấp.
- `userName eq` khớp giá trị đó, rồi đến email, rồi đến một `userName` mà tư cách thành viên ghi nhớ là đã bị từ chối (`scim.refusedUserName`, xem [Thay đổi thông tin người](#changing-people)), không phân biệt hoa thường. `externalId eq` khớp chính xác giá trị đó.
- `startIndex` và `count` hoạt động (mặc định 100, tối đa 200; `count=0` chỉ trả về tổng), và `cursor` cũng vậy. `totalResults` luôn là tổng.

### Thêm người {#adding-people}

`POST /scim/v2/Users` trả `201` khi nó tạo một tài khoản, thêm một tài khoản đã có, hoặc liên kết một thành viên mà thư mục chưa từng nêu tên.

- `userName` là bắt buộc. Tên miền của nó phải là một [tên miền đã xác minh](organizations#verified-domains-and-automatic-membership) của tổ chức này, hoặc một tên miền con chưa được tổ chức nào khác xác minh. Nếu không: `400 invalidValue`. Miền có đăng ký đã [hết hiệu lực](organizations#re-checking-a-verified-domain) không nhận thêm người mới, kể cả ở miền con chưa được xác minh riêng, nên người dùng chưa phải là thành viên đang hoạt động hoặc bị tạm ngưng của tổ chức cũng nhận `400 invalidValue`, còn thành viên mà thư mục chưa nêu tên thì được liên kết. Địa chỉ thuộc miền đó không được xác nhận, cũng không phải lý do để đưa một tài khoản từ nơi khác vào.
- Email của tài khoản là email chính (primary), nếu không có thì là email công việc, nếu không có nữa thì là `userName`. Quy tắc tên miền cho `userName` ở trên không áp cho địa chỉ này: tài khoản mới có thể có địa chỉ nằm ngoài các tên miền đã xác minh của tổ chức, hoặc thuộc miền đã hết hiệu lực.
- Một tài khoản đã có với email đó sẽ gia nhập. Kết quả là `409 uniqueness` nếu tài khoản không phải thành viên, email của nó không thuộc tên miền của tổ chức này, và nó không được tạo cho tổ chức này. Người mà thư mục đang liên kết khi quản trị viên gỡ họ có thể được thêm lại.
- Một tài khoản đã có nhưng chưa bao giờ xác nhận email sẽ mất mọi thứ trước đây dùng để đăng nhập vào nó ngay trước khi thư mục của tổ chức này liên kết nó lần đầu: mật khẩu, yếu tố thứ hai, đăng nhập bên ngoài, phiên và grant. Khi một đăng nhập công ty bị gỡ theo cách này gửi một địa chỉ khác với địa chỉ của tài khoản, lần đăng nhập tiếp theo của người đó qua nó không tìm thấy cả đăng nhập lẫn tài khoản và tạo một tài khoản thứ hai (khi tắt tạo tài khoản đúng lúc (just-in-time) thì nó bị từ chối với `access_denied`). Cách quay lại là [liên kết mã định danh](admin-api#link-external-identity) vào tài khoản thứ nhất (`POST /api/v1/profile/{userId}/identities`, với `provider` và `providerKey` mà tài khoản thứ hai liệt kê trong `externalLogins`). Tài khoản ghi lại rằng nó đã được [tiếp nhận](self-service-sso#adopting-an-account-that-never-confirmed-its-email), nên xóa một người đã được tiếp nhận theo cách này rồi tạo lại không gỡ bỏ gì, và thêm lại người mà quản trị viên đã gỡ trong khi thư mục đang liên kết họ cũng vậy. Tài khoản được liên kết bởi bản phát hành trước không có bản ghi này: nếu tổ chức cũng không có (`DELETE` đã xóa tư cách thành viên, hoặc quản trị viên đã gỡ hay thêm người này trước bản phát hành này), lần tạo tiếp theo được tính là lần đầu. Một yêu cầu tạo bị ứng dụng từ chối không thay đổi gì. Với người đã được mời vào tổ chức này mà chưa chấp nhận, liên kết mời vẫn dùng được, trừ khi tài khoản còn giữ một token đổi mật khẩu chưa dùng do một lần đăng nhập cấp: token đó bị xóa và liên kết cũng vậy, khi đó hãy gửi lại lời mời.
- Một thành viên đã được liên kết là `409`. Một `userName` hoặc `externalId` mà một thành viên khác của tổ chức này đang có cũng vậy. Ngoại lệ là một `PUT` hoặc `PATCH` vô hiệu hóa người đó, xem bên dưới.
- Một tài khoản mới có `organizationId` được đặt là tổ chức đó, trừ khi email của nó thuộc tên miền đã xác minh của một tổ chức khác. Email của nó chỉ được xác nhận nếu thuộc tên miền của tổ chức, hoặc một ứng dụng cấp phát trả lời `emailVerified`.
- Thư mục này không bao giờ đổi tên hay email của một tài khoản trên tên miền của tổ chức khác, và không thể chuyển một tài khoản sang địa chỉ như vậy. Khi đã xoá một người như thế, thêm lại sẽ là `409`.
- Bỏ trống `active` nghĩa là `true` với người đang được thêm. Nó chấp nhận một boolean hoặc các chuỗi `"True"` và `"False"`.

### Thay đổi thông tin người {#changing-people}

`PUT` và `PATCH` trên một người không phải thành viên là `404`.

- `active: false` tạm ngưng tư cách thành viên; `active: true` đưa nó về `active`.
- `active: true`, bằng `PUT` hoặc `PATCH`, cho người chưa phải là thành viên đang hoạt động hoặc bị tạm ngưng sẽ kiểm tra những gì `POST` kiểm tra, đối với địa chỉ hiện tại của tài khoản, mọi `userName` mà tư cách thành viên đang lưu (kể cả `userName` đã bị từ chối) và `userName` mà yêu cầu đưa ra: mỗi địa chỉ phải thuộc một miền mà tổ chức này đã xác minh (miền đã xác minh cụ thể nhất quyết định, nên tên miền con do tổ chức khác xác minh không thuộc tổ chức này), được các miền riêng của token cho phép, và khai báo miền đó chưa [hết hiệu lực](organizations#re-checking-a-verified-domain). Nếu không, trả về `400 invalidValue`, giống như với `POST`. Điều này áp dụng cho người được mời mà chưa chấp nhận, và người bị để ở trạng thái tạm ngưng bởi một lần tham gia không tiếp nhận ai. Tắt một người như vậy trong khi một trong các kiểm tra đó đang từ chối họ vẫn để họ là người chưa từng được tiếp nhận, và một `POST` sau đó không nhắc đến `active` vẫn giữ họ ở trạng thái tắt. Việc liên kết họ sau đó, bằng `PUT` hoặc bằng `PATCH` đối với `externalId` hay `userName`, không thay đổi điều này, và việc được báo lại rằng họ đang bị tắt cũng vậy. Vì vậy, người được mời tại một địa chỉ ngoài các miền của tổ chức này rồi được thư mục liên kết sẽ không được thư mục bật: `PUT` hoặc `PATCH` với `active: true` trả về `400`, còn `POST` trả về `409`. Họ trở thành hoạt động khi chấp nhận lời mời, hoặc khi quản trị viên đặt họ là hoạt động. Một khi thư mục đã tắt họ thì không thể chấp nhận lời mời nữa, và chỉ quản trị viên mới bật được họ. `DELETE` xóa tư cách thành viên: sau đó, việc chấp nhận lời mời không còn biến họ thành thành viên, `POST` vẫn trả về `409`, và quản trị viên phải thêm họ lại. Người bị tắt mà đã là thành viên (trong đó có người được thư mục tạo hoặc mời rồi tắt khi các kiểm tra đó đều đạt) vẫn là thành viên: `active: true` bật lại họ mà không cần các kiểm tra đó, kể cả khi miền của họ đã hết hiệu lực từ đó đến nay. Đây là chủ ý: bật lại một thành viên không phải là một lần tiếp nhận mới. Đổi địa chỉ trong một miền đã hết hiệu lực khiến địa chỉ mới ở trạng thái chưa xác nhận, kể cả với thành viên: xem [kiểm tra lại miền đã xác minh](organizations#re-checking-a-verified-domain).
- `PUT` xóa tên, ngôn ngữ và `externalId` mà nó bỏ trống; `PATCH` giữ nguyên chúng. Không thao tác nào xóa `userName`, và vai trò chỉ thay đổi khi `roles` được gửi.
- `PATCH` nhận `add` và `replace`, có hoặc không có `path`, `remove` chỉ khi có `path`, cùng các path có bộ lọc như `emails[type eq "work"].value`. Xóa `userName` hoặc `active`, hoặc ghi `id`, `meta` hay `groups`, là `400 mutability`.
- Email chỉ đi theo `userName` mới khi `userName` cũ chính là email. Nếu sau đó địa chỉ không được chuyển (người đó chưa chấp nhận lời mời, xác nhận quyền đối với một miền đã hết hiệu lực, một quy tắc khác bên dưới hoặc các miền của chính token từ chối địa chỉ), thì `userName` đó cũng không được lưu: câu trả lời hiển thị giá trị trước đó, và cùng yêu cầu đó gửi lại khi lý do từ chối không còn sẽ chuyển địa chỉ. Tư cách thành viên ghi nhớ tên bị từ chối là `scim.refusedUserName`, nên một thư mục không lưu `externalId` vẫn tìm được người đó: `userName eq` khớp với tên đó cũng như giá trị trước đó, và `POST` tên đó, hoặc đổi một thành viên khác sang tên đó, sẽ trả `409`. Tên là địa chỉ của một tài khoản khác thì không được nhớ, và tên về sau trở thành địa chỉ của một tài khoản thì không còn khớp nữa: đó là tên của người ấy, và `POST` với tên đó sẽ tạo họ. Nó bị bỏ khi tên được áp dụng hoặc thư mục gửi một tên khác. Khi yêu cầu đưa ra `userName` mới cùng với một giá trị `emails` mới khác, `userName` được lưu đúng như đã gửi dù địa chỉ giữ nguyên, và cùng yêu cầu đó gửi lại khi lý do từ chối không còn sẽ chuyển địa chỉ sang giá trị `emails`. Địa chỉ thực sự được chuyển thì phải được [chứng minh](#a-change-of-address).
- Một `userName`, `externalId` hoặc email mà người khác đang có là `409`. Ngoại lệ là `PUT` hoặc `PATCH` có `active: false`: `userName` hoặc `externalId` mà thành viên khác đang có được giữ nguyên như cũ, email mà tài khoản khác đang có hoặc không phải địa chỉ hợp lệ cũng vậy (không trả về `400 invalidValue`), phần còn lại của yêu cầu vẫn được áp dụng, và phản hồi hiển thị các giá trị đang lưu.
- `active: true` cho người có lần tạo chưa bao giờ hoàn tất bị từ chối như một lần tạo, với `400 invalidValue`, khi xác nhận quyền đối với miền của họ đã [hết hiệu lực](organizations#re-checking-a-verified-domain).
- Địa chỉ của người còn lời mời đang mở, của tổ chức này hay tổ chức khác, không bị chuyển. Yêu cầu định chuyển nó sẽ không ghi tên, ngôn ngữ hay email, và câu trả lời hiển thị những gì đang lưu. Thư mục không bao giờ đóng một lời mời: bật hoặc tắt người đó, gỡ họ ra rồi tạo lại đều để lời mời vẫn mở ([Lời mời](organizations#invitations) nói điều gì đóng nó).

Một tài khoản có thể thuộc nhiều tổ chức. Tổ chức này chỉ được ghi **tên, ngôn ngữ và email** khi email của tài khoản, và email mới, nằm trong tên miền đã xác minh của nó, hoặc khi SCIM đã tạo tài khoản cho nó, không email nào trong hai thuộc tên miền đã xác minh của tổ chức khác và không tổ chức nào khác có người đó. Nếu không, các thay đổi ấy được chấp nhận nhưng không được áp dụng, và phản hồi cho thấy những gì tài khoản đang lưu. `active`, `roles`, `userName` và `externalId` vẫn được áp dụng. Khi xác nhận quyền đối với tên miền của email hiện tại của tài khoản đã [hết hiệu lực](organizations#re-checking-a-verified-domain), riêng tên miền không đổi được địa chỉ nào: email mới chỉ được ghi khi SCIM đã tạo tài khoản cho tổ chức này.

Thư viện không lưu thuộc tính enterprise, địa chỉ, số điện thoại hay ảnh từ SCIM. Chúng, cùng các thuộc tính khác mà thư viện không lưu, được chấp nhận và bỏ qua.

### Tài khoản và `active` {#accounts-and-active}

`Scim:DeactivateAccounts` (mặc định `false`) cho biết thư mục có đóng cả tài khoản hay không:

| Request | Tắt | Bật, với tài khoản do tổ chức quản lý |
|---|---|---|
| `active: false` | tạm ngưng tư cách thành viên | đồng thời đóng tài khoản |
| `DELETE` | xóa tư cách thành viên | đồng thời đóng tài khoản |
| `active: true`, hoặc một `POST` thêm người đó | đưa tư cách thành viên về `active` | đồng thời mở lại tài khoản đã đóng |

Tài khoản đã đóng không thể đăng nhập, và các phiên cùng grant của nó bị thu hồi. **Một tài khoản đã đóng chặn người đó ở mọi tổ chức.** Tài khoản không bao giờ bị xóa.

**Email** của tài khoản, chứ không phải `userName`, quyết định tổ chức có quản lý nó hay không:

- thuộc tên miền đã xác minh của tổ chức này: được quản lý;
- thuộc tên miền đã xác minh của tổ chức khác: không được quản lý, bất kể `userName` là gì;
- không thuộc tên miền đã xác minh nào: chỉ được quản lý nếu tài khoản được tạo cho tổ chức này (`createdAccount`, hoặc `organizationId` của tài khoản). Host nhập (import) người dùng phải đặt một trong hai.

Trong khi yêu cầu xác nhận tên miền đã [mất hiệu lực](organizations#re-checking-a-verified-domain), một tài khoản đang giữ lời mời vào tổ chức này mà chưa ai chấp nhận, và không được tạo cho lời mời đó, thì không được quản lý: nó có thể thuộc về người nắm giữ mới của tên miền.

Với tài khoản mà tổ chức không quản lý, `active` và `DELETE` chỉ thay đổi tư cách thành viên, và cả hai đều không mở một tài khoản đã đóng. Với tài khoản mà tổ chức quản lý, nó mở lại tài khoản đã đóng bất kể ai đã đóng. Tắt lại thiết lập này không mở lại tài khoản của ai. Token theo phạm vi client không bị nó ảnh hưởng.

`DELETE` cũng gỡ người đó khỏi các nhóm của tổ chức, trả `204`, và là `404` khi lặp lại. Giống như khi xoá qua API, `organizationId` của tài khoản cũng được xoá trống nếu nó trỏ tới tổ chức này và email của tài khoản thuộc một trong các miền đã xác minh của tổ chức. Nếu không, giá trị được giữ lại để thư mục có thể thêm lại đúng người đó. Khi giá trị đó, hoặc `AllowAutoMembership` đối với email thuộc miền, vẫn sẽ đưa người đó vào, tư cách thành viên không bị xóa mà được giữ lại ở trạng thái [`removed`](organizations#granting-membership): không token nào nêu tổ chức cho họ, SCIM và API thành viên không hiển thị họ, và việc đăng nhập không thêm họ lại. (Một tổ chức tắt `RequireMembershipForTokens` vẫn được nêu trong yêu cầu hỏi đến nó.) Trong các trường hợp khác, tư cách thành viên bị xóa, và người đó lại là thành viên nếu sau này `AllowAutoMembership` được bật hoặc họ đăng nhập qua kết nối SSO riêng của tổ chức. `DELETE` không gọi ứng dụng cấp phát nào: ứng dụng biết được việc này qua [sự kiện](organizations#organization-events) `organization.member.removed`.

### Kiểm tra chỗ (seat) {#seat-check}

Khi `active` bật cho một người (một thành viên mới, một người đã được mời hoặc đang bị tạm ngưng, hoặc một tài khoản đã đóng đang được mở lại), mọi ứng dụng cấp phát đều được hỏi trước: [Kết nạp vào tổ chức](provisioning#organization-admission). Một lời từ chối là `400 invalidValue` kèm lý do của ứng dụng. Mọi lỗi khác là `503`, và có thể gửi lại request.

### Vai trò {#roles}

Người dùng theo phạm vi tổ chức có `roles`. Một bản đồ vai trò chuyển các tên của thư mục thành [vai trò tổ chức](organizations#organization-scoped-roles). Host đặt mặc định cho mọi tổ chức:

```json
{ "Scim": { "RoleMap": { "OrgAdmin": ["Administrator"], "User": ["Member"] }, "DefaultRole": "Member" } }
```

- `roleMap` riêng của một tổ chức thay thế toàn bộ `Scim:RoleMap`. `defaultRole` của nó được ưu tiên trước `Scim:DefaultRole`, và `Member` được dùng khi cả hai đều không được đặt. Tên được so khớp không phân biệt hoa thường. Thư viện không kèm sẵn bản đồ nào.
- Thư mục chỉ quản lý các vai trò mà bản đồ nêu tên, và vai trò mặc định. Mọi vai trò khác, chẳng hạn `AccountOwner`, không bao giờ được thêm hay gỡ.
- Một giá trị mà bản đồ không nêu tên sẽ bị bỏ qua và ghi log. Thành viên không còn vai trò được quản lý nào sẽ nhận vai trò mặc định.
- `roles` trong phản hồi liệt kê các tên trong bản đồ ứng với những vai trò mà người đó nắm giữ. Tên đầu tiên được đánh dấu `primary`.
- `remove` theo bộ lọc nhận `roles[value eq "…"]` hoặc `roles[primary eq "…"]`. Mọi bộ lọc khác là `400 invalidFilter`.

### Nhóm {#groups}

- Các nhóm thuộc về tổ chức. Mọi thông tin xác thực theo phạm vi tổ chức của nó đều thấy cùng các nhóm; mọi nhóm khác là `404`.
- Mọi thành viên của một nhóm phải là thành viên của tổ chức. `POST` và `PUT` bị từ chối toàn bộ với `400 invalidValue`, nêu tên từng thành viên bị từ chối. `PATCH` áp dụng những thành viên còn lại, rồi trả `400`.
- `externalId` là duy nhất trong tổ chức. `Auth:MaxScimGroupsPerClient` là số nhóm tối đa mà một tổ chức có thể có (`403`), và `Auth:MaxScimGroupMembers` cũng được áp dụng.
- `groupRoles` trong cài đặt của tổ chức ánh xạ `displayName` của một nhóm, không phân biệt hoa thường, sang các vai trò. Chúng được tính như các vai trò khác của thành viên, và được giữ tách riêng khỏi các vai trò đó: xem [Vai trò theo phạm vi tổ chức](organizations#organization-scoped-roles). `roles` của SCIM không hiển thị chúng.
- [Ánh xạ nhóm sang vai trò](#group-to-role-mapping) trên toàn tenant không bao giờ đọc các nhóm của một tổ chức.
- Claim `groups` chỉ liệt kê các nhóm của một tổ chức trên token được cấp cho tổ chức đó tới một thành viên `active`.
- Các ứng dụng có `ReceiveGroups` được hỏi về từng thay đổi: [Callback nhóm](provisioning#group-callbacks).
- `503` nghĩa là một ứng dụng hoặc một kho lưu trữ đã lỗi. Hãy gửi lại request.

### Kiểm toán và sự kiện {#audit-and-events}

Tác nhân kiểm toán là `scim:{clientId}/token/{tokenId}` với token thư viện và `scim:organization:{orgId}` với token bên ngoài. Các action là `scim.organization_member_added`, `scim.organization_member_linked`, `scim.user_created`, `scim.user_replaced`, `scim.user_patched`, `scim.user_deleted`, `scim.group_created`, `scim.group_replaced`, `scim.group_patched` và `scim.group_deleted`, mỗi action đều kèm id của tổ chức.

`IAuthHook` được báo về một tài khoản mới và một tài khoản bị thay đổi, không bao giờ về một lần xóa. Các thay đổi về tư cách thành viên phát ra [sự kiện tổ chức](organizations#organization-events). Một thay đổi chỉ ở `userName` hoặc `externalId` không phát ra sự kiện nào, và một request bị từ chối cũng vậy.

## Việc đổi địa chỉ {#a-change-of-address}

Một thư mục gửi cùng một yêu cầu khi đổi tên một người và khi giao một tài khoản cho người khác. Vì vậy, một khi `PUT` hoặc `PATCH` SCIM gán cho tài khoản một địa chỉ email khác, không thứ gì tài khoản có trước đó mở được nó cho đến khi địa chỉ mới được chứng minh. Điều này áp dụng cho token theo phạm vi client, và cho thư mục của một tổ chức ở nơi nó [được phép ghi địa chỉ](#changing-people).

Đổi chữ hoa chữ thường không phải là đổi địa chỉ. Một tài khoản được chuyển trở lại, khi địa chỉ mới vẫn chưa được chứng minh, về địa chỉ mà nó đã được chứng minh lần gần nhất sẽ mở như trước. Những phiên đã kết thúc vẫn kết thúc.

Một thư mục dùng token theo phạm vi client gửi một địa chỉ trong `userName` và một địa chỉ khác trong `emails`, bằng các yêu cầu `PATCH` riêng, sẽ đổi địa chỉ của tài khoản mỗi lần, và mỗi lần đổi đều làm người đó bị đăng xuất.

### Cho đến khi địa chỉ được chứng minh {#until-the-address-is-proven}

- Người đó bị đăng xuất. Refresh token, mã ủy quyền, device code và các liên kết đã gửi qua thư ngừng hoạt động. `/connect/authorize`, việc chấp thuận thiết bị, việc chấp thuận quyền, việc trả lời một yêu cầu phê duyệt và việc đổi yếu tố thứ hai từ chối ngay một phiên trước đó. Ở những nơi khác, phiên còn hiệu lực đến lần kiểm tra security stamp tiếp theo (`Auth:SecurityStampRevalidationMinutes`, mặc định 30), và cho đến lúc đó vẫn có thể đọc phiên và danh sách ứng dụng (`GET /api/auth/session`, `GET /api/auth/apps`), đọc và đổi hồ sơ, liệt kê và chấm dứt các chấp thuận quyền và grant, liệt kê các yêu cầu phê duyệt, tra cứu và từ chối một device code, đăng xuất, và, khi dùng [phiên phía máy chủ](auth-api#sessions-self-service), liệt kê các phiên của tài khoản và chấm dứt chúng, kể cả những phiên mở sau khi đổi địa chỉ, cùng với refresh token của chúng.
- `/connect/userinfo` từ chối access token cũ với `401`, token exchange từ chối nó khi là `subject_token` với `invalid_grant`, và [introspection](auth-api#token-introspection-rfc-7662) trả lời `active: false`. Khi là `actor_token`, vốn chỉ được kiểm tra là một token hợp lệ của client đang gọi, token cũ được chấp nhận và không thay đổi gì trong kết quả. Một API tự kiểm tra access token chấp nhận nó cho đến khi nó hết hạn.
- Introspection trả lời `active: false` cho mọi token của tài khoản cho đến khi địa chỉ được chứng minh, kể cả token mà quản trị viên đã cấp kể từ lúc đổi.
- Việc chứng minh không khôi phục gì cả. Một access token hoặc refresh token có từ trước đó vẫn bị từ chối, và những gì được đổi lấy từ một lần đăng nhập hoặc một lần chấp thuận thiết bị đang diễn ra khi địa chỉ thay đổi cũng vậy.
- Mật khẩu đúng, hoặc passkey, được trả lời `403 address_changed`. Mật khẩu sai được trả lời như trước.
- Một đăng nhập công ty mà tài khoản đã có, khi nó không chứng minh được địa chỉ, sẽ bị trả về kèm [`error=address_changed`](auth-api#sign-in-rule-refusals).
- Khi việc đặt lại mật khẩu [không phải là đường vào](#how-the-person-gets-back-in), một đăng nhập công ty báo `address_changed_contact_admin` thay vào đó, và passkey dưới một quy tắc đăng nhập loại mật khẩu ra nhưng vẫn cho phép passkey cũng vậy. Mật khẩu ở đó, và passkey trên tên miền được định tuyến hoặc dưới một quy tắc loại passkey ra, được trả lời như với mọi tài khoản; dưới một quy tắc chỉ cho phép đăng nhập công ty thì đó là `403 sign_in_method_not_allowed`. Ứng dụng đăng nhập hiển thị mã mới mà không có liên kết đặt lại.
- `EmailConfirmed` và `email_verified` không cho biết địa chỉ đã được chứng minh hay chưa. Thay đổi bởi token theo phạm vi client giữ chúng nguyên như cũ. Thư mục của một tổ chức chỉ xác nhận địa chỉ mới khi địa chỉ nằm trong tên miền đã xác minh của tổ chức và xác nhận tên miền đó chưa [hết hiệu lực](organizations#re-checking-a-verified-domain).

### Người đó vào lại bằng cách nào {#how-the-person-gets-back-in}

Một đăng nhập công ty mà tài khoản đã có, và việc quản trị viên xác nhận, giữ lại các phương thức đăng nhập của tài khoản và thu hồi các grant của nó thêm một lần nữa, nhưng giữ lại các liên kết mật khẩu đã gửi đến địa chỉ mới.

**Bằng một đăng nhập công ty mà tài khoản đã có.** Một lần đăng nhập qua nó mở tài khoản, và tài khoản giữ lại mật khẩu, passkey, yếu tố thứ hai và các đăng nhập công ty của mình. Nhà cung cấp phải gửi địa chỉ mới, và không được báo `email_verified: false`. Tên miền không được định tuyến đến một kết nối khác. Và kết nối phải là kết nối có thể [tiếp nhận tài khoản](self-service-sso#domains-an-organization-has-verified) theo địa chỉ đó, hoặc kết nối được tin cậy cho địa chỉ đó: nó thuộc tổ chức đã xác minh tên miền, với xác nhận chưa hết hiệu lực, hoặc nó không thuộc tổ chức nào và hoặc liệt kê tên miền trong `AllowedDomains` hoặc chưa tổ chức nào xác minh tên miền đó. Khi nhà cung cấp nhận diện người theo địa chỉ, sau cách này địa chỉ cũ vẫn nằm trên tài khoản như một đăng nhập: [hãy gỡ nó](#what-an-administrator-can-do) trước khi địa chỉ đó chuyển cho người khác.

Tại một kết nối không thuộc tổ chức nào và không có `AllowedDomains`, trên một tên miền chưa tổ chức nào xác minh, bằng chứng đó chỉ là lời của nhà cung cấp, kể cả khi nhà cung cấp không cho biết địa chỉ đã được xác minh hay chưa. Khi một nhà cung cấp cho người dùng tự sửa địa chỉ của mình, hãy đặt `AllowedDomains` cho kết nối, để mọi tên miền khác bị từ chối, hoặc xác minh tên miền, để một kết nối không chứng minh được địa chỉ ở đó trừ khi nó thuộc tổ chức đó hoặc liệt kê tên miền. Cả hai đều không ngăn được một người chọn địa chỉ của đồng nghiệp trong tên miền mà kết nối được tin cậy, nên nhà cung cấp phải là nơi chỉ quản trị viên mới đổi được địa chỉ.

**Bằng cách đặt lại mật khẩu.** [Quên mật khẩu](auth-api#forgot-password) gửi một liên kết đến địa chỉ mới, kể cả với tài khoản không có mật khẩu. Đặt lại mật khẩu không phải là đường vào khi tên miền của địa chỉ mới được định tuyến đến một kết nối, hoặc một [quy tắc đăng nhập](organizations#sign-in-rules) loại mật khẩu: ở đó không đăng nhập được bằng mật khẩu, và không có gì được gửi. Việc đặt lại trước tiên gỡ mật khẩu cũ, yếu tố thứ hai, passkey và các đăng nhập công ty, nên người đó thiết lập lại chúng.

**Với tư cách người mới.** Đặt lại mật khẩu, lần đăng nhập đầu tiên bằng một đăng nhập công ty mà tài khoản chưa có, và một tài khoản [nhận lại bằng đăng ký](user-upgrade) đều được tính là người mới: những gì tài khoản có trước đó bị gỡ, rồi tài khoản mở. Khi việc đặt lại không phải là đường vào, cũng không thể nhận lại tài khoản bằng đăng ký. Một nhà cung cấp nhận diện người theo địa chỉ của họ (NameID `emailAddress` của SAML, hoặc một `sub` chính là địa chỉ) gửi một đăng nhập mới sau khi đổi địa chỉ, nên đây là điều mà người dùng của họ nhận được. Khi kết nối không được tiếp nhận tài khoản, lần đăng nhập đó bị từ chối với `access_denied`.

Đăng nhập công ty không đưa được người đó vào khi:

- nhà cung cấp gửi một địa chỉ khác với địa chỉ của tài khoản: vẫn là địa chỉ cũ, hoặc một bí danh mà họ luôn gửi. Hãy xác nhận địa chỉ với tư cách quản trị viên, trước mọi lần đặt lại mật khẩu, vì việc đặt lại cũng gỡ luôn đăng nhập công ty. Trên tên miền được định tuyến, khi đó việc xác nhận là đường vào lại duy nhất. Việc xác nhận không giúp được khi đăng nhập công ty đó không có trên tài khoản: người đó chưa từng dùng nó, hoặc nó đã bị gỡ bởi quản trị viên, bởi một lần đặt lại mật khẩu hoặc bởi một lời mời được gửi lại. Nếu kết nối tạo tài khoản (`JitProvisioningEnabled`), lần đăng nhập của họ sẽ tạo một tài khoản thứ hai, trống. Các lần đăng nhập sau với cùng mã định danh cũng mở tài khoản thứ hai đó, kể cả khi chúng gửi địa chỉ mới. Nếu kết nối không tạo tài khoản, lần đăng nhập bị từ chối với `access_denied`. Để lần đăng nhập mở tài khoản thứ nhất, hãy liên kết nó với tài khoản đó (`POST /api/v1/profile/{userId}/identities`): xem **Gộp một tài khoản thứ hai** bên dưới.
- `AllowedDomains` của kết nối không liệt kê tên miền mới. Lần đăng nhập bị từ chối với `access_denied` cho đến khi có, và việc xác nhận địa chỉ không thay đổi điều đó.
- người đó còn thuộc một tổ chức khác, và tổ chức của kết nối chưa xác minh tên miền mới hoặc xác nhận đó đã hết hiệu lực. Hãy xác nhận địa chỉ, hoặc để người đó đặt lại mật khẩu khi việc đặt lại là đường vào.
- nhà cung cấp nhận diện người đó theo địa chỉ và kết nối không được tiếp nhận tài khoản. Định danh mới là một đăng nhập mới, nên chỉ xác nhận thì không giúp được gì, và sau khi xác nhận, tài khoản không có mật khẩu cũng không còn được gửi thư đặt lại nữa. Hãy đặt lại trước, khi việc đặt lại là đường vào, hoặc [liên kết định danh mới](admin-api#link-external-identity) (`POST /api/v1/profile/{userId}/identities`).

### Quản trị viên có thể làm gì {#what-an-administrator-can-do}

**Xác nhận địa chỉ**, khi tài khoản vẫn là của cùng một người. Gửi `PUT /api/v1/profile` với `emailConfirmed: true` và địa chỉ mới của tài khoản trong `email`, kể cả khi tài khoản đã hiển thị là đã xác nhận. Nếu thiếu `email`, hoặc nêu địa chỉ khác, phản hồi là `409 confirmed_email_required` và không có gì thay đổi, nên một biểu mẫu gửi lại `emailConfirmed: true` mỗi lần lưu không xác nhận một địa chỉ mà không ai đã xem. `POST /api/v1/profile/confirm-email` làm điều tương tự với token của một thư xác minh.

Khi nhà cung cấp nhận diện người theo địa chỉ, địa chỉ cũ vẫn nằm trên tài khoản như một đăng nhập. Trước khi địa chỉ đó chuyển cho người khác, hãy [gỡ đăng nhập đó](admin-api#unlink-external-identity) (`DELETE /api/v1/profile/{userId}/identities/{provider}/{externalUserId}`), nếu không đăng nhập công ty của người đó sẽ mở tài khoản này.

**[Gửi lại lời mời](admin-api#resend-invite)** để bắt đầu lại tài khoản từ đầu: những gì nó có bị gỡ, và một liên kết được gửi đến địa chỉ mới. Khi việc đặt lại [không phải là đường vào](#how-the-person-gets-back-in), yêu cầu bị từ chối với `409 address_confirmation_required` và không có gì bị gỡ: liên kết sẽ đặt một mật khẩu không đăng nhập được ở đâu cả. Hãy xác nhận địa chỉ thay vào đó.

**Gộp một tài khoản thứ hai**, khi một đăng nhập công ty đã tạo thêm một tài khoản khác cho cùng một người: [liên kết mã định danh](admin-api#link-external-identity) vào tài khoản thứ nhất (`POST /api/v1/profile/{userId}/identities`, với `provider` và `providerKey` mà tài khoản thứ hai liệt kê trong `externalLogins`), và xác nhận địa chỉ của tài khoản thứ nhất nếu nó vẫn đang chờ. Sau đó đăng nhập công ty sẽ mở tài khoản thứ nhất, và tài khoản thứ hai có thể được [xóa](admin-api#delete-user).

Mật khẩu do quản trị viên đặt không chứng minh địa chỉ. Việc người đó mở liên kết mà quản trị viên gửi bằng [`send-verification-email`](admin-api#send-verification-email) cũng vậy; liên kết này chỉ gửi đến địa chỉ chưa xác nhận.

### Trước khi một công ty chuyển sang tên miền mới {#before-a-company-moves-to-a-new-domain}

Thiết lập tên miền mới trên kết nối của họ trước. Thêm nó vào `AllowedDomains`, khi kết nối có danh sách này, và với một tổ chức thì [xác minh nó](organizations#domain-verification). Sau đó mới đổi địa chỉ trong thư mục. Một kết nối có `AllowedDomains` thiếu tên miền mới sẽ từ chối mọi người ở tên miền đó.

### Người mới cần một mục mới {#a-new-person-needs-a-new-entry}

Khi một tài khoản sẽ chuyển cho người khác, đừng đổi tên mục trong thư mục. Hãy thêm một mục mới cho người mới và gỡ mục cũ. Một mục đã đổi tên có thể giữ nguyên định danh mà nhà cung cấp dùng để đăng nhập (`sub` của OIDC, hoặc NameID persistent của SAML). Khi đó nó được coi là tên mới của cùng một người: lần đăng nhập công ty đầu tiên của người mới mở tài khoản vẫn còn mật khẩu, passkey và yếu tố thứ hai của người trước.

### Những gì được lưu {#what-is-stored}

Chừng nào địa chỉ chưa được chứng minh, tài khoản mang thuộc tính tùy chỉnh `authagonal:server_record_no_registration_can_write:address_moved_not_proven`. Máy chủ lưu trữ có `IUserStore` riêng phải lưu `CustomAttributes`. Khi các thuộc tính tùy chỉnh khác của tài khoản không còn chỗ cho nó, việc đổi địa chỉ bị từ chối với `400 invalidValue` của SCIM và không có gì được ghi. Yêu cầu đặt người đó thành không hoạt động không bị từ chối vì lý do này: địa chỉ giữ nguyên và phần còn lại được áp dụng. Yêu cầu của token theo phạm vi client cũng được áp dụng như vậy khi người đó đã không hoạt động sẵn và vẫn thế.

## Hạn chế đã biết {#known-limitations}

- **Kích thước nhóm:** một nhóm bị giới hạn ở `Auth:MaxScimGroupMembers` (mặc định 10.000), và nhà cung cấp lưu trữ cũng có giới hạn riêng vì một nhóm được lưu thành một mục: 1 MiB trên Azure Table Storage, đủ chứa 10.000 mặc định, và 400 KB trên DynamoDB, khoảng 10.500 thành viên với id 36 ký tự. Nhóm mà nhà cung cấp không chứa được sẽ bị từ chối với `400` `invalidValue` và được giữ nguyên như cũ.
- **Không có thao tác hàng loạt:** người dùng và nhóm phải được cấp phát từng cái một.
- **Không sắp xếp:** danh sách người dùng trả về theo thứ tự lưu trữ khi phân trang bằng con trỏ; danh sách nhóm được sắp theo ngày tạo.
- **Không quản lý mật khẩu:** người dùng được cấp phát qua SCIM chỉ xác thực qua SSO.
- **Tombstone, không xóa hẳn:** `DELETE` vô hiệu hóa và đánh dấu tombstone cho tài nguyên (một `GET` sau đó trả 404, theo RFC 7644 §3.6) thay vì xóa vĩnh viễn bản ghi người dùng cục bộ. Để xóa hẳn, hãy dùng admin API.
- **Client id:** đừng bắt đầu một client id bằng `organization:`. Các nhóm của tổ chức được lưu dưới tiền tố đó.
- **Tạo đồng thời:** hai `POST` cùng một lúc có thể cho hai thành viên của một tổ chức cùng một `externalId`.
- **`externalId` bị chiếm trong lúc tạo:** một `POST` tới `/scim/v2/Users` mà `externalId` bị tài khoản khác chiếm trong lúc đang ghi sẽ trả `500`, và để lại tài khoản vừa tạo không có chỉ mục `externalId` và không được cấp phát tới các ứng dụng. Gửi lại `POST` đó sẽ nhận `409` vì `userName` của nó.
- **Thay đổi bị từ chối hai lần:** một `PUT` hoặc `PATCH` mất `externalId` vào tay tài khoản khác, mà không khôi phục được tài khoản của mình, vì tài khoản đã bị ghi lại trong lúc đó hoặc vì địa chỉ cũ của nó đã bị dùng mất, sẽ trả `500` trong khi thay đổi vẫn được áp dụng, kể cả `externalId` trên tài khoản, còn chỉ mục vẫn trỏ tới tài khoản kia. Không bước nào sau lần ghi được chạy: một thay đổi đã vô hiệu hóa tài khoản sẽ để nguyên các grant của nó cho đến khi yêu cầu được gửi lại, lần đó trả `200`, thu hồi chúng và chạy các `IAuthHook`. Chỉ mục vẫn trỏ tới tài khoản kia.
