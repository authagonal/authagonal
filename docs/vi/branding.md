---
layout: default
title: Thương hiệu
locale: vi
---

# Tùy biến thương hiệu cho giao diện đăng nhập

SPA đăng nhập có thể được cấu hình lúc chạy thông qua tệp `branding.json` được phục vụ từ thư mục gốc web. Không cần build lại, chỉ cần mount cấu hình và tài nguyên của bạn vào.

## Cách hoạt động {#how-it-works}

Khi khởi động, SPA tải `/branding.json`. Nếu tệp không tồn tại hoặc không truy cập được, các giá trị mặc định sẽ được dùng. (Server host cũng có thể nhúng trực tiếp cấu hình dưới dạng một boot payload `<script type="application/json" id="authagonal-boot">`; khi có payload này, SPA đọc nó thay vì tải tệp.) Cấu hình này điều khiển:

- Tên ứng dụng (hiển thị ở phần đầu trang và tiêu đề trang)
- Ảnh logo, kèm tùy chọn một "chip" nền riêng cho từng chế độ
- Màu chủ đạo (nút, liên kết, viền focus), kèm tùy chọn một biến thể cho chế độ tối
- Màu nền trang và nền thẻ, theo từng chế độ
- Việc hiển thị liên kết quên mật khẩu và đăng ký
- Chế độ tối mặc định (sáng / theo hệ điều hành / tối)
- Các tùy chọn của bộ chọn ngôn ngữ
- Chân trang "Được cung cấp bởi Authagonal"
- CSS tùy chỉnh để tạo kiểu sâu hơn

Một host có nhiều ứng dụng có thể cho mỗi client OAuth một giao diện riêng bằng [bộ thương hiệu](#branding-sets).

## Tên tổ chức {#organisation-name}

Trên một host multi-tenant có phân giải tổ chức cho request (ví dụ một tên miền tùy chỉnh được gắn cố định
với một khách hàng), payload `authagonal-boot` có thể mang thành phần thứ ba bên cạnh `branding` và
`providers`:

```json
{
  "branding": { "appName": "Acme Corp", "...": "..." },
  "providers": {
    "providers": [
      { "connectionId": "acme-idp", "name": "Acme IdP", "loginUrl": "/oidc/acme-idp/login", "type": "oidc", "iconUrl": null }
    ],
    "autoChallenge": null,
    "turnstileSiteKey": null
  },
  "organization": { "id": "org_123", "slug": "widgets-inc", "name": "Widgets Inc" }
}
```

`organization` là `null` (hoặc không có thành phần này) khi request không phân giải được tổ chức nào:
một triển khai single-tenant, hoặc một triển khai không gắn tổ chức nào với tên miền tùy chỉnh của host này. Bản thân thư viện phân giải tổ chức cho một request ẩn danh, trước khi xác thực, theo thứ tự nêu trong [Tổ chức](organizations#organizations-on-the-login-page): trước hết là ghim host có thẩm quyền, rồi tổ chức của request ủy quyền, rồi một giới hạn client chỉ có một mục. Host có cơ chế phân giải trước xác thực riêng (Authagonal Cloud gắn một tổ chức cho mỗi tên miền tùy chỉnh) đặt ghim đó qua `ITenantContext` (`OrganizationId` cùng với `OrganizationIdIsAuthoritative`), mà `LoginBootPayloadBuilder.BuildAsync` phân giải thông qua `PreAuthOrganizationResolver`, hoặc tự dựng một record `LoginBootPayload` rồi truyền cho `LoginBootPayloadBuilder.InjectIntoShell`. `BuildAsync` không nhận tham số tổ chức nào.

Khi có `organization.name` và giá trị này khác `branding.appName`, đọc sau khi đã trộn [bộ thương hiệu](#branding-sets) và thương hiệu tổ chức, nếu có (không phân biệt hoa thường, đã cắt khoảng trắng,
để một tổ chức trùng tên với tenant không tạo ra "Acme / Đang đăng nhập vào Acme"),
thẻ đăng nhập hiển thị một dòng phụ dưới tiêu đề: "Đang đăng nhập vào {name}"
(`data-testid="login-org-name"`, khóa i18n `login.signingInTo`). Dòng này được hiển thị một lần, bởi phần đầu
`AuthLayout` dùng chung, nên mọi route được gắn qua nó (đăng nhập, đăng ký, quên/đặt lại
mật khẩu, các trang thử thách và thiết lập MFA, trang thiết bị, chấp thuận và chấp thuận cho agent, grant,
và tài khoản) đều hiển thị giống hệt nhau. Không có gì được hiển thị, và phần đầu giữ khoảng cách bình thường, khi
`organization` vắng mặt, là `null`, hoặc tên của nó trùng với `branding.appName`.

## Thương hiệu tổ chức {#organisation-branding}

Khi request được phân giải tới một tổ chức, `BrandingJson` của tổ chức đó được trộn theo từng trường đè lên thương hiệu nằm bên dưới: của tenant, với [bộ thương hiệu](#branding-sets) của client đè lên trên khi trang có bộ đó. Kết quả là thành viên `branding` của boot payload. Trường null hoặc không có sẽ kế thừa giá trị bên dưới, khóa không xác định bị bỏ qua, giá trị sai kiểu giữ giá trị bên dưới cho khóa đó, `languages` thay thế danh sách bên dưới, và một tài liệu sai định dạng không thay đổi gì. Tổ chức không thể đặt `showRegistration`. Các quy tắc nằm trong [Tổ chức](organizations#organization-branding) (`OrganizationBranding.Merge`).

Máy chủ độc lập dựng boot payload bằng `LoginBootPayloadBuilder` cho các route đăng nhập (`/login`, `/accept-invite` và các route SPA khác; đường dẫn gốc `/` được phục vụ dưới dạng `index.html` thuần, không có payload, nên không hiển thị tổ chức nào), và `MapAuthagonalLoginFallback()` nhúng nó dưới dạng `<script type="application/json" id="authagonal-boot">` ngay trước `</head>`. `branding.json` được đọc lại ở mỗi request, nên chỉnh sửa tệp đã mount có hiệu lực ngay; tệp không có hoặc sai định dạng được coi là `{}` (kèm cảnh báo nếu sai định dạng). Nếu có gì thất bại, `index.html` thuần được phục vụ và SPA lấy `/branding.json` như trước.

## Thương hiệu của tổ chức trong email lời mời {#organisation-branding-in-invitation-emails}

`Organization.BrandingJson` là một đối tượng JSON thuộc về host. Ngoài trang đăng nhập ([ở trên](#organisation-branding)), thư viện đọc nó trong email lời mời (`IEmailService.SendUserInviteEmailAsync`, xem [Tổ chức](organizations#inviting-people)). Với lời mời vào một tổ chức, bộ gửi tích hợp lấy từ đó `appName`, `logoUrl` và `primaryColor`, từng trường một, đặt lên trên các giá trị mặc định của chính email: `Authagonal`, không có logo và `#2563eb` (các giá trị mặc định của ứng dụng đăng nhập). Một trường vắng mặt, rỗng hoặc không phải chuỗi được coi là chưa đặt; logo phải là URL `https` tuyệt đối và màu phải là một màu CSS đơn giản (thập lục phân, `rgb()`/`hsl()` hoặc từ khóa), nếu không cũng được coi là chưa đặt. JSON sai định dạng bị bỏ qua: một lời mời không bao giờ bị từ chối vì thương hiệu của tổ chức.

Tiêu đề là tiêu đề lời mời đã bản địa hóa cùng tên ứng dụng, phần thân nêu tên tổ chức và mọi giá trị đều được mã hóa HTML. Một lời mời đơn giản (không có tổ chức) dùng các giá trị mặc định và nêu tên người gửi (`Email:SenderName`, nếu không thì `Authagonal`).

Host có `IEmailService` riêng không bị ảnh hưởng. `SendUserInviteEmailAsync` mặc định của interface gửi email đặt lại mật khẩu kèm liên kết chấp nhận; hãy ghi đè để gửi lời mời mang thương hiệu của riêng bạn. Trang mà liên kết mở ra, `/accept-invite`, là một phần của ứng dụng đăng nhập và lấy `branding.json` của tenant, với thương hiệu của tổ chức mà tham số `organization` nêu tên được trộn đè lên ([ở trên](#organisation-branding)). Liên kết tích hợp sẵn không nêu client nào, nên trang không có [bộ thương hiệu](#branding-sets).

## Bộ thương hiệu {#branding-sets}

Bộ thương hiệu là một tập thiết lập thương hiệu có tên cho các trang đăng nhập. Host định nghĩa những bộ mình cần, và mỗi client OAuth nêu tên nhiều nhất một bộ. Nhiều client có thể dùng chung một bộ. Người đăng nhập vào một client có nêu tên một bộ sẽ thấy các trang đăng nhập theo bộ đó.

Không trang nào đổi giao diện cho đến khi có một bộ và một client nêu tên nó. Bộ thương hiệu không thay đổi email nào.

### Định nghĩa một bộ và nêu tên nó {#define-a-set-and-name-it}

Một bộ có tên và một tài liệu thương hiệu cùng cấu trúc với `branding.json`. Định nghĩa các bộ trong [cấu hình](configuration#branding-sets) hoặc qua [admin API](admin-api#branding-sets). Client nêu tên bộ của mình trong `BrandingSet` (cấu hình) hoặc `brandingSet` (admin API):

```json
{
  "BrandingSets": [
    { "Name": "reader", "Branding": { "appName": "Reader", "primaryColor": "#0f766e" } },
    { "Name": "planner", "Branding": { "appName": "Planner", "primaryColor": "#7c3aed" } }
  ],
  "Clients": [
    { "ClientId": "reader-web", "BrandingSet": "reader" },
    { "ClientId": "planner-web", "BrandingSet": "planner" }
  ]
}
```

Tên gồm 1 đến 64 chữ cái ASCII, chữ số, `-`, `_` và `.`, bắt đầu bằng chữ cái hoặc chữ số. Tên phân biệt hoa thường: `reader` và `Reader` là hai bộ. Đăng ký client động không thể gán bộ cho client.

### Ba lớp {#the-three-layers}

Thương hiệu của một trang được dựng theo từng trường, theo thứ tự sau:

1. thương hiệu của tenant (`branding.json`);
2. rồi đến bộ của client;
3. rồi đến thương hiệu của [tổ chức](#organisation-branding).

Lớp sau thắng ở mỗi trường mà nó đặt. Trường null hoặc không có sẽ kế thừa. `languages` thay thế toàn bộ danh sách.

Ví dụ:

| Trường | Tenant | Bộ `reader` | Tổ chức | Trang hiển thị |
|---|---|---|---|---|
| `appName` | `Acme Corp` | `Reader` | | `Reader` |
| `primaryColor` | `#1a56db` | `#0f766e` | | `#0f766e` |
| `logoUrl` | `/branding/acme.svg` | `/branding/reader.svg` | `/branding/widgets.svg` | `/branding/widgets.svg` |
| `supportEmail` | `help@acme.com` | | | `help@acme.com` |

Dòng "Đang đăng nhập vào {organisation}" theo [quy tắc thông thường](#organisation-name), so với `appName` sau khi trộn, ở đây là `Reader`.

### Một bộ được đặt những gì {#what-a-set-may-set}

Một bộ được đặt mọi trường mà `branding.json` đặt được, tức 19 trường trong [Tùy chọn](#options):

`appName`, `logoUrl`, `primaryColor`, `supportEmail`, `showForgotPassword`, `showRegistration`, `customCssUrl`, `welcomeTitle`, `welcomeSubtitle`, `languages`, `poweredBy`, `darkMode`, `lightBg`, `lightCardBg`, `darkBg`, `darkCardBg`, `darkPrimaryColor`, `lightLogoBg`, `darkLogoBg`.

Trong đó có `showRegistration`, trường mà tổ chức vẫn không đặt được. Mọi khóa khác được lưu cùng bộ và không có tác dụng. Các màu email thuộc số đó.

### Trang tìm client của mình thế nào {#how-a-page-finds-its-client}

Trang đăng nhập đọc client từ chính địa chỉ của nó. Nó dùng cái đầu tiên có mặt trong số sau:

1. `client_id` trong `returnUrl` của trang;
2. tham số `client_id` của chính trang (lần đăng nhập của một thiết bị);
3. tham số `continue_client` của trang (liên kết từ một email).

Cái đầu tiên có mặt sẽ quyết định. Nếu client đó không xác định, bị vô hiệu hóa hoặc không nêu tên bộ nào, trang không có bộ, và cái tiếp theo không được thử. Tổ chức được tìm giống như khi không có bộ nào.

Một bộ không phải là riêng tư: bất kỳ ai biết client id đều có thể mở một trang đăng nhập mang bộ của client đó.

Bộ đến được trang qua payload `authagonal-boot`. Máy chủ độc lập gửi payload này trên mọi route đăng nhập trừ đường dẫn gốc `/`. Host tự phục vụ ứng dụng đăng nhập cần payload đó, từ `LoginBootPayloadBuilder`, để hiển thị các bộ.

### Những trang nào giữ client {#which-pages-keep-the-client}

Client của lần đăng nhập được giữ trên:

- các trang đăng nhập, đăng ký và quên mật khẩu, cùng các liên kết giữa chúng;
- các trang thử thách và thiết lập MFA, và trang chấp thuận;
- liên kết đặt lại mật khẩu gửi qua email. Trang đặt lại giữ lần đăng nhập trên các liên kết để đăng nhập và để yêu cầu lại;
- các địa chỉ `/login` mà liên kết xác nhận email dẫn tới, kể cả khi thất bại, và liên kết đăng nhập trên trang nhỏ của chính nó;
- lần quay về từ đăng nhập bên ngoài có `returnUrl`, kể cả khi nhà cung cấp OIDC trả lỗi, chẳng hạn đăng nhập bị hủy;
- `verification_uri_complete` của một thiết bị. Nó mang `client_id` khi client nêu tên một bộ, và trang thiết bị giữ giá trị đó trong suốt quá trình đăng nhập.

Những trường hợp sau không mang thương hiệu của client:

- device code được gõ tại `verification_uri`. Người đó chưa nêu client nào, và việc tra mã trước khi đăng nhập sẽ cho phép bất kỳ ai dò mã;
- yêu cầu đặt lại mật khẩu, hoặc đăng ký tài khoản, từ một trang chỉ có `continue_client`. Liên kết gửi qua email (để đặt lại mật khẩu hoặc xác nhận địa chỉ) mang theo `returnUrl`, mà trang đó không có;
- trang chấp thuận cho agent, trừ khi `returnUrl` của nó nêu tên một client. Id trong đường dẫn là của agent, không phải của ứng dụng;
- `/account` và `/grants` được mở riêng;
- trang nhỏ của máy chủ mà liên kết xác nhận email mở ra, vốn không có thương hiệu;
- host phục vụ ứng dụng đăng nhập mà không có boot payload.

### Khi không lấy được bộ {#when-a-set-cannot-be-had}

Một bộ không bao giờ chặn trang. Trang được phục vụ với thương hiệu của tenant, hoặc của tổ chức, khi:

- client không xác định hoặc bị vô hiệu hóa, hoặc không nêu tên bộ nào;
- client nêu tên một bộ không tồn tại. Log có cảnh báo nêu tên bộ;
- một store bị lỗi, hoặc không trả lời trong vòng hai giây. Log có cảnh báo.

Giá trị sai kiểu bên trong một bộ giữ giá trị bên dưới cho trường đó, kèm cảnh báo nêu tên bộ.

Store của các bộ, `IBrandingSetStore` (`Authagonal.Core.Stores`), là tùy chọn. Các provider Azure, AWS và SQL đăng ký một store, và client store của chúng giữ tên bộ. Host có provider riêng mà muốn dùng bộ thì đăng ký interface đó, và giữ `OAuthClient.BrandingSet` trong client store của mình. Host có provider riêng không đăng ký store nào vẫn khởi động và phục vụ như trước: các trang không có bộ, các route quản trị trả `501`, và phần `BrandingSets` bị bỏ qua kèm cảnh báo.

### Hoàn tác {#undo-it}

- **Một client.** Gửi `"brandingSet": ""` hoặc `null` trong một `PUT` tới [client](admin-api#clients). Trong cấu hình, đặt `"BrandingSet": ""`; xóa khóa thì giá trị đã lưu được giữ nguyên. Một mục `Clients` trong cấu hình có nêu tên một bộ sẽ đặt lại bộ đó ở lần khởi động sau, nên hãy sửa cả ở đó.
- **Một bộ.** `DELETE /api/v1/branding-sets/{name}`. Các client nêu tên nó vẫn giữ tên đó và quay về thương hiệu của tenant. Một bộ mới cùng tên sẽ lại áp dụng cho chúng. Hãy xóa nó cả khỏi phần `BrandingSets`, nếu không nó sẽ quay lại ở lần khởi động sau.

Thay đổi qua admin API có hiệu lực ở trang được phục vụ kế tiếp, không cần khởi động lại.

## Cấu hình {#configuration}

Đặt tệp `branding.json` vào thư mục `wwwroot/` (hoặc mount nó vào container Docker):

```json
{
  "appName": "Acme Corp",
  "logoUrl": "/branding/logo.svg",
  "primaryColor": "#1a56db",
  "darkPrimaryColor": "#3b82f6",
  "darkMode": "auto",
  "supportEmail": "help@acme.com",
  "showForgotPassword": true,
  "customCssUrl": "/branding/custom.css"
}
```

### Tùy chọn {#options}

| Thuộc tính | Kiểu | Mặc định | Mô tả |
|---|---|---|---|
| `appName` | `string` | `"Authagonal"` | Hiển thị ở phần đầu trang và tiêu đề tab trình duyệt |
| `logoUrl` | `string \| null` | `null` | URL tới ảnh logo. Khi được đặt, nó thay thế phần đầu dạng chữ. |
| `primaryColor` | `string` | `"#2563eb"` | Màu hex cho nút, liên kết và chỉ báo focus |
| `supportEmail` | `string \| null` | `null` | Email liên hệ hỗ trợ (dành cho sử dụng trong tương lai) |
| `showForgotPassword` | `boolean` | `true` | Hiện/ẩn liên kết "Quên mật khẩu?" trên trang đăng nhập |
| `showRegistration` | `boolean` | `false` | Hiện/ẩn liên kết tự đăng ký |
| `customCssUrl` | `string \| null` | `null` | URL tới tệp CSS tùy chỉnh được tải sau các style mặc định |
| `welcomeTitle` | `LocalizedString` | `null` | Lời chào tùy chọn hiển thị dưới phần đầu trên các trang xác thực (chuỗi thường hoặc `{ "en": "...", "de": "..." }`). Không hiển thị gì khi không đặt. |
| `welcomeSubtitle` | `LocalizedString` | `null` | Dòng tùy chọn dưới `welcomeTitle`, cùng định dạng. Không hiển thị gì khi không đặt. |
| `languages` | `array \| null` | `null` | Các tùy chọn của bộ chọn ngôn ngữ (`[{ "code": "en", "label": "English" }, ...]`). `null` hiển thị mọi ngôn ngữ được phát hành trừ các locale vui (xem [Bản địa hóa](localization)). |
| `poweredBy` | `boolean` | `true` | Hiện/ẩn chân trang "Được cung cấp bởi Authagonal" trên các trang xác thực |
| `darkMode` | `"off" \| "auto" \| "force"` | `"auto"` | Giao diện mặc định khi khách truy cập chưa chọn: `"off"` (chỉ sáng), `"auto"` (theo thiết lập của hệ điều hành), `"force"` (luôn tối). Nút chuyển giao diện của khách truy cập vẫn được ưu tiên. |
| `lightBg` | `string \| null` | `null` | Màu nền trang ở chế độ sáng |
| `lightCardBg` | `string \| null` | `null` | Màu nền thẻ/biểu mẫu ở chế độ sáng |
| `darkBg` | `string \| null` | `null` | Màu nền trang ở chế độ tối |
| `darkCardBg` | `string \| null` | `null` | Màu nền thẻ/biểu mẫu ở chế độ tối |
| `darkPrimaryColor` | `string \| null` | `null` | Ghi đè `primaryColor` ở chế độ tối |
| `lightLogoBg` | `string \| null` | `null` | Nền chip logo ở chế độ sáng (xem bên dưới) |
| `darkLogoBg` | `string \| null` | `null` | Nền chip logo ở chế độ tối (xem bên dưới) |

Giá trị màu phải là màu hex (`#rgb`, `#rrggbb`, `#rrggbbaa`) hoặc một biểu thức `rgb()`/`rgba()`/`hsl()`/`hsla()`; mọi giá trị khác đều bị bỏ qua. Các màu theo từng chế độ được chèn vào dưới dạng một quy tắc `<style id="branding-theme-vars">` sau các style đi kèm: các giá trị `light*` tại `:root:where(:not(.dark))`, nên chúng không bao giờ áp dụng ở chế độ tối; các giá trị tối tại `.dark`; và `primaryColor` tại `:root`, vì đó là màu cơ sở cho cả hai chế độ. `:where()` không thêm độ ưu tiên (specificity), nên `customCssUrl` vẫn ghi đè được tất cả.

### Chip nền cho logo {#logo-background-chip}

Nếu logo của bạn có hình màu trắng hoặc trong suốt, nó có thể biến mất trên nền thẻ sáng. Hãy đặt `lightLogoBg` và/hoặc `darkLogoBg` để hiển thị logo bên trong một "chip" bo góc, có khoảng đệm, với màu nền đó:

```json
{
  "logoUrl": "/branding/logo.svg",
  "lightLogoBg": "#1c1e22",
  "darkLogoBg": "#1c1e22"
}
```

Chip (một phần tử bao `data-auth="logo-chip"` được điều khiển bởi biến CSS `--auth-logo-bg`) chỉ có khoảng đệm và màu nền khi nền logo được cấu hình, nên các tenant không đặt giá trị này vẫn thấy logo nằm sát trên thẻ y như trước. Hai trường này độc lập với nhau: chỉ đặt `lightLogoBg` để đặt logo trong chip ở chế độ sáng và để trống ở chế độ tối.

## Ví dụ Docker {#docker-example}

Mount các tệp thương hiệu vào container:

```bash
docker run -p 8080:8080 \
  -v ./my-branding/branding.json:/app/wwwroot/branding.json \
  -v ./my-branding/logo.svg:/app/wwwroot/branding/logo.svg \
  -v ./my-branding/custom.css:/app/wwwroot/branding/custom.css \
  -e Storage__ConnectionString="..." \
  -e Issuer="https://auth.example.com" \
  authagonal
```

Hoặc với docker-compose:

```yaml
services:
  authagonal:
    build: .
    ports:
      - "8080:8080"
    volumes:
      - ./my-branding/branding.json:/app/wwwroot/branding.json
      - ./my-branding/assets:/app/wwwroot/branding
    environment:
      - Storage__ConnectionString=...
      - Issuer=https://auth.example.com
```

## CSS tùy chỉnh {#custom-css}

Tùy chọn `customCssUrl` tải thêm một stylesheet sau các style mặc định, nên các quy tắc của bạn được ưu tiên. Hữu ích để đổi phông chữ, chỉnh khoảng cách, hoặc tạo lại kiểu cho các phần tử cụ thể. URL phải cùng origin (URL tương đối như `/branding/custom.css` là được); stylesheet khác origin sẽ bị âm thầm bỏ qua.

### Thuộc tính tùy chỉnh CSS {#css-custom-properties}

Giao diện đăng nhập cung cấp một số thuộc tính tùy chỉnh CSS để điều khiển chi tiết:

| Thuộc tính | Mặc định | Mô tả |
|---|---|---|
| `--brand-primary` | `#2563eb` | Màu chủ đạo cho nút, liên kết, viền focus |
| `--auth-bg` | `#f3f4f6` | Màu nền trang |
| `--auth-card-bg` | `#ffffff` | Màu nền thẻ/biểu mẫu |
| `--auth-logo-bg` | `transparent` | Nền chip logo (khoảng đệm của chip chỉ xuất hiện khi nền logo được cấu hình) |
| `--auth-radius` | `0.5rem` | Bán kính bo góc cho thẻ xác thực |
| `--auth-font` | *(kế thừa; bộ phông hệ thống)* | Họ phông chữ cho thẻ xác thực |
| `--auth-heading` | `#111827` | Màu chữ tiêu đề |

Các biến màu ở đây ánh xạ trực tiếp tới các trường cấu hình (`primaryColor`, `lightBg`/`darkBg`, `lightCardBg`/`darkCardBg`, `lightLogoBg`/`darkLogoBg`), nên hãy ưu tiên dùng cấu hình cho các thay đổi màu đơn giản và để dành CSS tùy chỉnh cho mọi thứ khác.

Ghi đè chúng trong CSS tùy chỉnh của bạn:

```css
:root {
  --brand-primary: #059669;
  --auth-bg: #0f172a;
  --auth-card-bg: #1e293b;
  --auth-heading: #f8fafc;
}
```

Giao diện đăng nhập dùng Tailwind CSS. CSS tùy chỉnh có thể nhắm vào các phần tử HTML chuẩn và các lớp tiện ích của Tailwind. Các component giao diện được export (`Button`, `Input`, `Card`, `Alert`, v.v.) dùng Tailwind bên trong.

## Chế độ tối {#dark-mode}

SPA đăng nhập đi kèm các giao diện sáng, tối và **hệ thống**. Nút chuyển giao diện luôn hiển thị trong bố cục. Lựa chọn của người dùng được lưu vào `localStorage` dưới khóa `auth-theme`.

### Cách hoạt động {#how-it-works-1}

- **Mặc định**: cho đến khi khách truy cập chọn giao diện, tùy chọn thương hiệu `darkMode` quyết định giá trị mặc định: `"off"` (sáng), `"auto"` (hệ thống, mặc định), hoặc `"force"` (tối). Khi khách truy cập đã dùng nút chuyển, lựa chọn của họ luôn được ưu tiên.
- **Phát hiện**: khi giao diện là "hệ thống", SPA theo dõi `window.matchMedia('(prefers-color-scheme: dark)')` và tự động áp dụng lại giao diện khi thiết lập của hệ điều hành thay đổi.
- **Áp dụng**: SPA bật/tắt lớp `.dark` trên `<html>`. Biến thể dark của Tailwind (`&:where(.dark, .dark *)`) kích hoạt các style tối đã được biên dịch vào mọi component.
- **Lưu trữ**: các lựa chọn tường minh "sáng" / "tối" / "hệ thống" được lưu trong `localStorage`.

### Biến CSS {#css-variables}

Các giá trị sáng được khai báo tại `:root`; các giá trị ghi đè cho chế độ tối có phạm vi trong `.dark`, nên thương hiệu của tenant trong `customCssUrl` luôn được ưu tiên khi được cung cấp.

| Biến | Sáng | Tối |
|---|---|---|
| `--auth-bg` | `#f3f4f6` (hoặc `lightBg`) | `#030712` (hoặc `darkBg`) |
| `--auth-card-bg` | `#ffffff` (hoặc `lightCardBg`) | `#111827` (hoặc `darkCardBg`) |
| `--auth-heading` | `#111827` | `#f9fafb` |
| `--auth-logo-bg` | `transparent` (hoặc `lightLogoBg`) | `transparent` (hoặc `darkLogoBg`) |
| `--brand-primary` | `#2563eb` (hoặc `primaryColor`) | giá trị của chế độ sáng (hoặc `darkPrimaryColor`) |

### Tắt hoặc ghi đè {#disabling-or-overriding}

Thương hiệu của tenant luôn được ưu tiên. Để ép dùng một giao diện duy nhất, hãy đặt giá trị của riêng bạn trong `customCssUrl`:

```css
/* Force dark palette regardless of user choice */
:root {
  --auth-bg: #0f172a;
  --auth-card-bg: #1e293b;
  --auth-heading: #f8fafc;
}
.dark {
  --auth-bg: #0f172a;
  --auth-card-bg: #1e293b;
  --auth-heading: #f8fafc;
}
```

Để bỏ hẳn nút chuyển giao diện, hãy dùng cách tích hợp qua gói npm, import `AuthLayout` và render mà không có nút chuyển, hoặc fork SPA.

### Thuộc tính dữ liệu {#data-attributes}

Mọi phần tử của biểu mẫu đăng nhập đều có thuộc tính `data-auth` để nhắm CSS và tự động hóa kiểm thử:

| Thuộc tính | Phần tử |
|---|---|
| `data-auth="page"` | Phần tử bao ngoài của trang |
| `data-auth="header"` | Phần đầu trang |
| `data-auth="logo-chip"` | Phần tử bao quanh ảnh logo (chỉ có khoảng đệm khi đặt nền logo) |
| `data-auth="logo"` | Ảnh logo |
| `data-auth="app-name"` | Tiêu đề tên ứng dụng |
| `data-auth="welcome-title"` / `data-auth="welcome-subtitle"` | Các dòng tùy chọn `welcomeTitle` / `welcomeSubtitle` (chỉ có khi được đặt) |
| `data-auth="content"` | Vùng nội dung chính |
| `data-auth="languages"` | Bộ chọn ngôn ngữ |
| `data-auth="language-trigger"` | Nút mở bộ chọn ngôn ngữ |
| `data-auth="theme-toggle"` | Nút chuyển giao diện sáng/hệ thống/tối |
| `data-auth="powered-by"` | Chân trang "Được cung cấp bởi Authagonal" |
| `data-auth="login-form"`, `"email-field"`, `"password-field"`, `"submit-button"` | Biểu mẫu đăng nhập và các phần của nó (chỉ trên trang đăng nhập) |

Nhắm vào chúng trong CSS tùy chỉnh của bạn:

```css
[data-auth="header"] {
  background: linear-gradient(135deg, #667eea, #764ba2);
}
```

### Ví dụ: nền và phông chữ tùy chỉnh {#example-custom-background-and-font}

```css
/* custom.css */
body {
  font-family: 'Inter', sans-serif;
  background-color: #0f172a;
}
```

## Các mức tùy biến {#customization-tiers}

| Mức | Việc bạn làm | Cách cập nhật |
|---|---|---|
| **Chỉ cấu hình** | Mount `branding.json` + logo | Liền mạch: cập nhật image Docker, giữ nguyên các mount |
| **Cấu hình + CSS** | Thêm `customCssUrl` với các style ghi đè | Tương tự, các lớp CSS ổn định |
| **Gói npm** | `npm install @authagonal/login`, tùy chỉnh `branding.json`, build vào `wwwroot/` | Cập nhật được: `npm update` kéo phiên bản mới |
| **Fork SPA** | Clone `login-app/`, sửa mã nguồn, tự build | Bạn sở hữu giao diện, cập nhật phía server độc lập |
| **Tự viết** | Xây dựng một frontend hoàn toàn tùy chỉnh dựa trên auth API | Toàn quyền kiểm soát, xem [Auth API](auth-api) để biết hợp đồng |

Xem `demos/custom-server/` để có một ví dụ hoạt động với thương hiệu tùy chỉnh (giao diện xanh lá, "Acme Corp").
