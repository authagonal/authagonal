---
layout: default
title: SSO tự phục vụ
locale: vi
---

# Onboarding SSO tự phục vụ

Khi bạn đã [liên kết một kết nối](oidc-federation) tới IdP của khách hàng, câu hỏi tiếp theo
là: **điều gì xảy ra khi một người chưa từng đăng nhập xuất hiện?** Authagonal cung cấp cho bạn
ba chế độ đối với người dùng chưa biết đó, từ chặt chẽ nhất tới cởi mở nhất (từ chối mọi người dùng chưa biết, yêu cầu ngữ cảnh
lời mời, hoặc tự động cấp phát từ một tên miền được phép), cùng các cơ chế kiểm soát để ngăn một IdP *bên ngoài* trở thành
một cái bẫy tự gây hại. Hai chế độ đầu được trình bày chung trong Chế độ 1, chế độ thứ ba trong Chế độ 2. Hướng dẫn này nói về việc chọn và nối dây chế độ bạn muốn.

Tất cả đều là cấu hình theo từng kết nối: các mục nạp sẵn `OidcProviders` và `SamlProviders`, các bản ghi đã lưu
`OidcProviderConfig` / `SamlProviderConfig`, và admin API. Các nút điều chỉnh liên quan:

| Nút điều chỉnh | Tác dụng | Giao thức |
|---|---|---|
| `JitProvisioningEnabled` | Có được phép tạo người dùng chưa biết hay không? | OIDC, SAML |
| `ProvisioningAttributeParams` | Yêu cầu *ngữ cảnh lời mời* trên request trước khi tạo người dùng. | OIDC, SAML |
| `AllowUninvitedJit` | Cho phép tự tạo tài khoản mà **không** cần lời mời (được gắn thẻ theo kết nối). | OIDC, SAML |
| `IsExternalConnection` | Đánh dấu một IdP bên thứ ba để các cờ chỉ dành cho bên thứ nhất không thể áp dụng. | Chỉ OIDC |
| `InteractionPath` | Hiển thị một trang của ứng dụng đăng nhập (tên/điều khoản) *trước khi* liên kết. | Chỉ OIDC |

Nơi có thể đặt từng nút là điều quan trọng, vì admin API không cung cấp tất cả chúng:

- **Cấu hình nạp sẵn (`OidcProviders`, `SamlProviders`):** mọi nút ở trên tồn tại cho giao thức đó. Các kết nối
  được nạp sẵn sẽ được áp dụng lại từ cấu hình ở mỗi lần khởi động, nên với một kết nối được nạp sẵn,
  `JitProvisioningEnabled` và `AllowUninvitedJit` đến từ phần nạp sẵn, không phải từ giá trị được lưu gần nhất.
- **SAML admin API** (`POST` / `PUT /api/v1/saml/connections`): `JitProvisioningEnabled`,
  `ProvisioningAttributeParams` và `AllowUninvitedJit`.
- **OIDC admin API** (`POST /api/v1/oidc/connections`): `JitProvisioningEnabled` và `InteractionPath`
  (phải bắt đầu bằng `/`). `ProvisioningAttributeParams`, `AllowUninvitedJit` và `IsExternalConnection`
  chỉ đặt được qua phần khởi tạo với OIDC, và route cập nhật OIDC không thay đổi mục nào trong số đó. Xem
  [Admin API](admin-api) và [Liên kết OIDC](oidc-federation).

## Chế độ 1: chỉ theo lời mời (từ chối người không được mời) {#posture-1-invite-only-reject-the-uninvited}

Đây là mặc định. Với `JitProvisioningEnabled: false`, một người dùng SSO chưa biết bị từ chối thẳng
(`access_denied`, "contact your administrator"), đó là điều bạn muốn khi mọi người dùng phải được quản trị viên
hoặc SCIM tạo trước.

Nếu bạn muốn JIT nhưng *chỉ* khi có lời mời, hãy bật JIT **và** khai báo
`ProvisioningAttributeParams`. Những tham số này nêu tên các tham số query `/authorize` nằm trong danh sách cho phép, mang ngữ cảnh
lời mời (ví dụ `acceptKind`, `acceptToken`). Người dùng chưa biết chỉ được cấp phát khi ít nhất một trong các
tham số đó thực sự được gửi kèm giá trị; một lần đăng nhập SSO trơn không có lời mời bị từ chối với `access_denied`
("This login requires an invitation"), nên một lần đăng nhập lạc không thể âm thầm tự cấp phát một tài khoản/tổ chức mới.
Các tham số được đọc từ query của URL `/authorize` mà người dùng đang quay về (`RelayState` với
SAML); OIDC còn dự phòng bằng chính query của request callback.

```json
{
  "OidcProviders": [
    {
      "ConnectionId": "acme-entra",
      "ConnectionName": "Acme (Entra)",
      "MetadataLocation": "https://login.microsoftonline.com/<tenant>/v2.0/.well-known/openid-configuration",
      "ClientId": "…", "ClientSecret": "…",
      "AllowedDomains": ["acme.com"],
      "JitProvisioningEnabled": true,
      "ProvisioningAttributeParams": ["acceptKind", "acceptToken"]
    }
  ]
}
```

Không có `RedirectUrl` nào cần đặt: `redirect_uri` của callback được suy ra theo từng request là
`{issuer}/oidc/callback`, nên hãy đăng ký URI đó với IdP upstream. Một `RedirectUrl` được nạp sẵn sẽ bị bỏ qua.

Các tham số được ghi lại nằm trên `CustomAttributes` của người dùng JIT và tới được
[trình xử lý `Try` cấp phát](provisioning), vốn là lớp kiểm soát thực sự đối với các *giá trị* (ví dụ
"invite token này có khớp với email này không?"). Authagonal ghi lại các khóa nằm trong danh sách cho phép; trình cấp phát của bạn quyết định
chúng có hợp lệ không. Nếu `Try` trả lời `approved: false`, người dùng vừa được tạo sẽ bị xóa và trình duyệt nhận
`400 provisioning_rejected`.

## Chế độ 2: tự phục vụ (tự động cấp phát người dùng thuộc tên miền được phép) {#posture-2-self-service-auto-provision-an-allowed-domain-user}

Với kịch bản "bất kỳ nhân viên nào của khách hàng cũng chỉ cần đăng nhập là có tài khoản", hãy đặt `AllowUninvitedJit: true`. Khi đó
một người dùng chưa biết từ một **tên miền được phép** sẽ được cấp phát ngay cả khi không có ngữ cảnh lời mời, và Authagonal gắn thẻ họ
bằng kết nối mà họ đi qua để trình cấp phát của bạn có thể đặt họ vào đúng tenant thay vì
tạo ra một tenant mới. Việc kiểm tra tên miền chỉ áp dụng khi `AllowedDomains` không rỗng: một kết nối
không liệt kê tên miền nào sẽ chấp nhận bất kỳ tên miền nào mà IdP của nó khẳng định, nên hãy liệt kê chúng trên mọi kết nối tự phục vụ.

```json
{
  "ConnectionId": "acme-entra",
  "AllowedDomains": ["acme.com"],
  "JitProvisioningEnabled": true,
  "ProvisioningAttributeParams": ["acceptKind", "acceptToken"],
  "AllowUninvitedJit": true
}
```

Thẻ này đến dưới dạng thuộc tính tùy chỉnh `federated_connection`. Giá trị của nó là `ConnectionName` của kết nối
(không phải `ConnectionId`), và nó chỉ được ghi khi người dùng được tạo mà không có ngữ cảnh lời mời, nên một
người dùng được mời sẽ mang các tham số đã ghi lại thay vào đó. Trình xử lý `Try` của bạn rẽ nhánh dựa trên nó:

```javascript
app.post('/provisioning/try', async (req, res) => {
  const { userId, email, customAttributes } = req.body;

  if (customAttributes?.acceptToken) {
    // Invited: validate the invite and add them to that org.
    const org = await validateInvite(customAttributes.acceptToken, email);
    if (!org) return res.json({ approved: false, reason: 'Invalid invite' });
    stage(userId, { orgId: org.id, role: customAttributes.acceptKind ?? 'member' });
    return res.json({ approved: true, organizationId: org.id });
  }

  if (customAttributes?.federated_connection) {
    // Self-service: no invite, but they came through a known enterprise connection.
    const org = await orgForConnection(customAttributes.federated_connection);
    stage(userId, { orgId: org.id, role: 'member' });
    return res.json({ approved: true, organizationId: org.id });
  }

  return res.json({ approved: false, reason: 'No invite and no known connection' });
});
```

`AllowUninvitedJit` là tùy chọn bật theo từng kết nối: một kết nối khai báo `ProvisioningAttributeParams` nhưng
**không** đặt nó thì vẫn chỉ theo lời mời.

Ba bước kiểm tra nữa chạy trước khi bất kỳ người dùng chưa biết nào được tạo, bất kể bạn chọn chế độ nào:

- **Tên miền không được thuộc về một kết nối khác.** Nếu chỉ mục tên miền SSO định tuyến tên miền email của người dùng
  tới một kết nối khác, lần đăng nhập bị từ chối với `access_denied` ("This email domain is
  managed by a different identity provider").
- **Chỉ OIDC: upstream phải đã xác minh email.** Khi upstream không báo `email_verified` là true (đọc từ id_token, hoặc từ
  response userinfo khi email đến từ đó), lần đăng nhập bị
  từ chối với `access_denied`. Trường hợp id_token ghi `email_verified: false` mà không nêu địa chỉ cũng vậy, kể cả khi userinfo cung cấp địa chỉ và cho là đã xác minh. Assertion SAML không có cờ như vậy, nên SAML dựa vào `AllowedDomains`
  thay thế.
- **Tên miền không được là tên miền đã được một tổ chức khác xác minh.** Xem
  [Tên miền mà một tổ chức đã xác minh](#domains-an-organization-has-verified).

`federated_connection` là một tên thuộc tính được dành riêng. Nó không bao giờ được phát ra trên token, claim cùng tên trong id_token
của một upstream OIDC bị loại bỏ, và việc tự đăng ký ẩn danh không thể đặt nó, nên chỉ các callback SSO
mới có thể khẳng định một tài khoản đã đi qua kết nối nào.

## Tên miền mà một tổ chức đã xác minh {#domains-an-organization-has-verified}

Một tổ chức đã [xác minh một miền](organizations#domain-verification) thì nắm giữ nó, và không kết nối nào bảo đảm
cho một địa chỉ thuộc miền đó thay mặt một tổ chức khác. Quy tắc giống nhau cho SAML và OIDC, và áp dụng cho lần
đăng nhập liên kết đầu tiên, tức lần mà subject upstream chưa được liên kết với tài khoản nào:

| Kết nối | Tiếp nhận tài khoản đã tồn tại | Tạo người dùng chưa biết |
|---|---|---|
| Thuộc tổ chức đã xác minh tên miền | được phép | đã xác nhận |
| Thuộc bất kỳ tổ chức nào khác | bị từ chối | bị từ chối |
| Cấp tenant, `AllowedDomains` liệt kê tên miền | được phép | đã xác nhận |
| Cấp tenant, không có `AllowedDomains` | bị từ chối | được tạo với `EmailConfirmed` là false |

"Được phép" vẫn phụ thuộc vào các bước kiểm tra khác trên trang này. Một lần tiếp nhận bị từ chối không gỡ bỏ
đăng nhập bên ngoài nào của tài khoản và không cấp tư cách thành viên nào. Người dùng được tạo ở trạng thái chưa xác nhận không
[tự động tham gia tổ chức](organizations#verified-domains-and-automatic-membership). Tên miền được so sánh nguyên vẹn
và không phân biệt chữ hoa chữ thường; một `acme.com` đã xác minh không nói gì về `eu.acme.com`.

**Một tên miền chưa tổ chức nào xác minh thì không được quy tắc này bảo vệ.** Khi đó các kết nối chỉ được xét theo
`AllowedDomains`, chỉ mục tên miền SSO, với OIDC là `email_verified`, và với kết nối riêng của một tổ chức là
[việc tài khoản thuộc về ai](#an-account-that-belongs-to-another-organization). Hãy xác minh một tên miền để nắm giữ nó.

OIDC có thêm một quy tắc: một upstream báo `email_verified` là **false**, trong id_token hoặc, khi id_token mang địa chỉ
mà không có claim này, tại userinfo endpoint, không thể tiếp nhận tài khoản đã tồn tại hoặc gỡ đăng nhập của kết nối
khác khỏi tài khoản đó, bất kể tên miền của kết nối quy định gì. Một upstream không gửi claim này thì không bị đối xử
như vậy.

Bước kiểm tra này đọc toàn bộ danh sách tổ chức. Nó chạy ở các lần đăng nhập liên kết đầu tiên, và ở lần đăng nhập sau của
một tài khoản đã liên kết thì để quyết định có ghi nhận địa chỉ của tài khoản là đã được chấp nhận hay không (xem
[Tổ chức](organizations)): khi chưa có ghi nhận chấp nhận nào cho địa chỉ đó và lần đăng nhập khẳng định địa chỉ đó. Ở đó
bước kiểm tra không từ chối ai, và nếu không đọc hoặc ghi được một kho lưu trữ thì lần đăng nhập vẫn tiếp tục và không ghi nhận gì.
Nó cũng chạy cho một tài khoản đã liên kết có [địa chỉ đã đổi](scim#a-change-of-address) chưa được chứng minh. Ở đó
nó quyết định lần đăng nhập có chứng minh được địa chỉ hay không, và lần không chứng minh được sẽ bị từ chối.
Nếu không đọc được danh sách, tên miền được coi là đã được một tổ chức khác xác minh.
Một kết nối cấp tenant có `AllowedDomains` liệt kê tên miền thì không cần danh sách và không bị ảnh hưởng.

Trừ khi [việc đổi địa chỉ](scim#a-change-of-address) của một thư mục chưa được chứng minh, một tài khoản đã được liên kết
với subject upstream không bị xét lại. Nó đăng nhập như trước, và qua một kết nối theo
phạm vi tổ chức, nó được cấp tư cách thành viên đang hoạt động của tổ chức đó nếu chưa có hàng nào (một hàng
`suspended` vẫn bị tạm ngưng). Vì vậy việc xác minh một tên miền, hay gỡ bỏ một tư cách thành viên, không chấm dứt
một liên kết đã tạo trước đó. Để chấm dứt, hãy hủy liên kết danh tính
(`DELETE /api/v1/profile/{userId}/identities/{provider}/{externalUserId}`) hoặc gỡ kết nối. Để giữ một người ở ngoài
tổ chức trong khi liên kết vẫn còn, hãy tạm ngưng tư cách thành viên thay vì gỡ bỏ nó.

### Tài khoản thuộc về một tổ chức khác {#an-account-that-belongs-to-another-organization}

Kết nối riêng của một tổ chức không tiếp nhận tài khoản đã tồn tại thuộc về một tổ chức khác, trừ khi tổ chức của kết
nối đã xác minh tên miền của địa chỉ và xác nhận đó chưa [hết hiệu lực](organizations#re-checking-a-verified-domain). Một tài khoản thuộc về tổ chức khác khi nó có tư cách thành viên `active`,
`suspended` hoặc `invited` của một tổ chức đó, hoặc khi thẻ `organizationId` của nó là bất cứ giá trị nào khác với id của tổ chức này
hoặc giá trị cũ chỉ tổ chức này (giá trị mà tổ chức được tạo ra từ đó khi [backfill](organizations#backfill), hoặc tên
hiển thị nếu không ghi lại giá trị như vậy), dù có tổ chức nào ứng với thẻ đó hay không. Lời mời vào tổ chức của kết
nối không gỡ bỏ quy tắc này. Lần đăng nhập bị từ chối với `access_denied` như trên, kể cả khi không đọc được các tư
cách thành viên. Tài khoản đã liên kết với kết nối vẫn đăng nhập như trước, trừ khi
[địa chỉ đã đổi](scim#a-change-of-address) của nó chưa được chứng minh. Kết nối không thuộc tổ chức nào thì không bị quy
tắc này ảnh hưởng.

Khi xác nhận đã hết hiệu lực, điều này ảnh hưởng đến chính thành viên của tổ chức: người là thành viên đang hoạt động
của tổ chức này và của một tổ chức khác, và chưa từng đăng nhập qua kết nối, sẽ bị từ chối. Khi một
[quy tắc đăng nhập](organizations#sign-in-rules) trên miền chỉ cho phép kết nối đó, đăng nhập bằng mật khẩu và đặt lại
mật khẩu của họ cũng bị từ chối, nên họ không đăng nhập được cho đến khi bản ghi được tìm thấy lại hoặc tài khoản được
liên kết thủ công.
Một thành viên của cả hai mà thư mục đã đổi địa chỉ cũng bị từ chối với đăng nhập mà tài khoản đã có, cho đến khi địa chỉ
được [chứng minh](scim#a-change-of-address) bằng cách khác.

Để kết nối tiếp nhận được tài khoản như vậy, hãy để tổ chức của nó
[xác minh tên miền](organizations#domain-verification). Quản trị viên cũng có thể liên kết thủ công từng tài khoản
([`POST /api/v1/profile/{userId}/identities`](admin-api)). Người dùng đã đăng nhập không có cách nào tự thêm liên kết.

## Tiếp nhận một tài khoản chưa từng xác nhận email {#adopting-an-account-that-never-confirmed-its-email}

Một lần đăng nhập liên kết gắn vào tài khoản đã tồn tại theo email sẽ **tiếp nhận** tài khoản đó. Nếu địa chỉ của tài khoản
đã được xác nhận (`EmailConfirmed`), tài khoản giữ nguyên mọi thứ nó có. Nếu chưa, hoặc một thư mục
[đã đổi địa chỉ](scim#a-change-of-address) và chưa ai chứng minh địa chỉ mới, mọi thứ trước đó có thể dùng để đăng nhập vào
nó sẽ ngừng hoạt động ngay tại thời điểm tiếp nhận, áp dụng như nhau cho SAML và OIDC, cho kết nối theo phạm vi tổ chức lẫn
kết nối tự động liên kết:

- mật khẩu, và mọi mật khẩu đang chờ xác nhận, bị gỡ bỏ,
- các yếu tố MFA, passkey và mã khôi phục bị gỡ bỏ,
- mọi đăng nhập bên ngoài khác bị hủy liên kết, kể cả những cái do quản trị viên liên kết,
- security stamp được xoay vòng và mọi grant, refresh token cùng access token được theo dõi đều bị thu hồi.

Danh tính liên kết chỉ được liên kết sau khi tất cả những việc trên đã thành công; nếu bất kỳ bước nào thất bại, lần
đăng nhập thất bại và lần sau sẽ thử lại. Một phiên trình duyệt được cấp trước đó kết thúc ở lần kiểm tra security stamp
tiếp theo (`Auth:SecurityStampRevalidationMinutes`, mặc định 30). Cho đến lúc đó, phiên này đã bị từ chối tại
`/connect/authorize`, khi chấp thuận thiết bị và khi chấp thuận quyền. Khi đó tài khoản không còn mật khẩu, và luồng đặt
lại mật khẩu không gửi email cho tài khoản không có mật khẩu, nên chủ sở hữu đăng nhập qua nhà cung cấp danh tính. Bản
thân việc tiếp nhận không đánh dấu địa chỉ là đã xác nhận. Nếu địa chỉ được xác nhận trong khi lần đăng nhập đầu tiên đó đang diễn ra và trước khi việc xóa bắt đầu, lần đăng nhập thất bại mà không xóa hay liên kết gì, và lần đăng nhập tiếp theo tiếp nhận một tài khoản đã xác nhận. Việc xóa đã bắt đầu thì được làm cho xong và danh tính được liên kết; mật khẩu đặt sau khi việc xóa bắt đầu được giữ lại.

**Một tài khoản chỉ được tiếp nhận theo cách này một lần.** Tài khoản ghi lại rằng việc đó đã được thực hiện, kèm địa
chỉ liên quan, và lần đăng nhập đầu tiên sau đó qua một kết nối khác được tin cậy cho địa chỉ này vẫn giữ mật khẩu,
yếu tố thứ hai và phiên đăng nhập; yếu tố đã đăng ký vẫn được yêu cầu như với mọi tài khoản. Liên kết tới một kết nối
khác vẫn được xử lý như với mọi tài khoản: bị gỡ khi kết nối mới có thẩm quyền đối với tên miền, nếu không thì việc
đăng nhập bị từ chối. Một kết nối được tin cậy cho một địa chỉ khi nó không thuộc tổ chức nào, hoặc tổ chức của nó đã
xác minh tên miền và xác nhận đó chưa hết hiệu lực.

- Khi kết nối của một tổ chức tiếp nhận một tài khoản ở tên miền chưa ai xác minh, hoặc tên miền mà chính tổ chức đó giữ bằng một xác nhận đã hết hiệu lực, việc đó chỉ được ghi nhớ cho tổ chức
  ấy. Một kết nối được tin cậy khác vẫn gỡ những gì tài khoản đang có.
- Tài khoản do một kết nối không thuộc tổ chức nào tạo ra, ở địa chỉ mà kết nối đó bảo đảm, và chưa từng có mật khẩu
  cũng không bị đặt lại. Tài khoản được tạo ở địa chỉ mà kết nối không bảo đảm sẽ bị kết nối hoặc thư mục tiếp theo
  bảo đảm được địa chỉ đó đặt lại.
- Tài khoản được chuẩn bị bằng tự đăng ký, hoặc tạo qua kết nối của tổ chức khác, sẽ bị đặt lại.
- Bản ghi gắn với địa chỉ: khi tài khoản chuyển sang địa chỉ khác, nó không còn hiệu lực. Chừng nào
  [việc đổi địa chỉ](scim#a-change-of-address) của một thư mục chưa được chứng minh, lần liên kết đầu tiên đặt lại tài
  khoản bất kể đã ghi nhận gì.
- [`POST /scim/v2/Users`](scim#adding-people) của thư mục tổ chức tuân theo cùng quy tắc.

Bản ghi là thuộc tính tùy chỉnh `authagonal:server_record_no_registration_can_write:federated_adoption` trên tài khoản, được cả kho Azure Table, SQL và DynamoDB
lưu giữ. Máy chủ lưu trữ có `IUserStore` riêng phải lưu `CustomAttributes`. Chỉ máy chủ Authagonal ghi các thuộc tính bắt
đầu bằng `authagonal:`. Tài khoản được tiếp nhận hoặc tạo bởi bản phát hành trước không có bản ghi, nên lần liên kết đầu
tiên tiếp theo với một tài khoản như vậy mà địa chỉ vẫn chưa được xác nhận sẽ gỡ những gì nó đang có, một lần. Bản ghi cũng bị
bỏ qua với tài khoản mà thêm nó vào sẽ khiến thuộc tính tùy chỉnh vượt 32.500 ký tự dạng JSON (24.000 trên Azure Table có bộ mã hóa trường, và trên mọi kho lưu trữ đối với tài khoản do kết nối tạo ra): tài khoản vẫn được tiếp
nhận hoặc tạo, một cảnh báo được ghi vào log, và lần liên kết đầu tiên tiếp theo khi địa chỉ chưa được xác nhận lại gỡ những gì
nó đang có.

## Ngăn IdP bên ngoài trở thành cái bẫy tự gây hại {#keep-external-idps-from-becoming-foot-guns}

Một vài cờ của kết nối OIDC là an toàn trên một kết nối do **bạn** kiểm soát nhưng nguy hiểm trên một IdP bên thứ ba
tùy ý:

- **`UseUpstreamSubjectAsUserId`**: upstream chọn id người dùng cục bộ. Trên provider liên kết chia sẻ của chính bạn,
  điều đó giữ cho các id khớp nhau; trên IdP của khách hàng, nó để *họ* chọn id người dùng của bạn.
- **`AutoLinkExistingByEmail`**: gắn một lần đăng nhập liên kết vào một tài khoản cục bộ đã tồn tại theo email,
  bỏ qua bước kiểm tra quyền sở hữu tên miền. Với hộp thư đã được xác minh và kết nối bên thứ nhất thì ổn; trên một IdP bên ngoài, đó là
  một đòn bẩy để chiếm đoạt tài khoản.

Hãy đánh dấu các kết nối bên thứ ba là **bên ngoài** và những cờ đó sẽ bị vô hiệu hóa ngay cả khi được đặt:

```json
{
  "ConnectionId": "acme-entra",
  "IsExternalConnection": true,
  "UseUpstreamSubjectAsUserId": false,
  "AutoLinkExistingByEmail": false
}
```

`IsExternalConnection` mặc định là `false` (bên thứ nhất) nên các kết nối hiện có không bị ảnh hưởng. Hãy đặt nó trên
mọi kết nối OIDC trỏ tới IdP của người khác; khi đó một lỗi cấu hình về sau không thể trao cho IdP đó
quyền kiểm soát danh tính cục bộ. Kết nối SAML không có cờ nào trong số này, nên ở đó không có gì cần vô hiệu hóa.
(Việc gắn một danh tính liên kết vào một tài khoản đã tồn tại vẫn còn đòi hỏi thêm rằng
`AllowedDomains` của kết nối bảo đảm cho tên miền của email: xem
[Liên kết OIDC: Bảo mật](oidc-federation).)

## Thu thập thông tin trước khi liên kết {#collect-something-before-federating}

Đôi khi bạn cần hiển thị cho người dùng một trang **trước khi** chuyển họ tới IdP: tên hiển thị của khách, một
ô đánh dấu đồng ý điều khoản, một bộ chọn gói. `InteractionPath` (chỉ với kết nối OIDC) nêu tên một route của ứng dụng đăng nhập để hiển thị
trước:

```json
{ "ConnectionId": "guest-link", "InteractionPath": "/guest" }
```

Khi một request `idp_hint={ConnectionId}` chưa xác thực tới `/connect/authorize`, Authagonal chuyển hướng tới
`{LoginAppUrl}{InteractionPath}?returnUrl=<authorize url>&connection={id}` thay vì đi thẳng tới IdP
(`LoginAppUrl` mặc định là `/login`, và đường dẫn phải bắt đầu bằng `/`). Cùng việc chuyển hướng đó xảy ra khi
kết nối duy nhất hoặc kết nối khớp tên miền của một [tổ chức](#organisation-scoped-connections) được tự động challenge,
và khi `prompt=login` buộc xác thực lại thông qua một `idp_hint`. Trang của bạn thu thập những gì nó cần,
nối các giá trị vào query của `returnUrl` (nơi `PassthroughParams` /
`ProvisioningAttributeParams` đọc chúng), rồi tự tiếp tục tới `/oidc/{id}/login`. Một trang
xác định rằng không cần tương tác có thể tiếp tục ngay lập tức.

## Kết nối theo phạm vi tổ chức {#organisation-scoped-connections}

Mọi thứ ở trên mô tả một kết nối **cấp tenant**: kết nối mà toàn bộ tenant dùng chung, có
`AllowedDomains` nhận một tên miền email cho mọi màn hình đăng nhập mà tenant phục vụ. Đó là hình thức
phù hợp khi bạn liên kết tới một khách hàng cho mỗi tenant. Nó là hình thức sai khi một tenant phục vụ nhiều
[tổ chức](organizations) khách hàng và mỗi tổ chức mang IdP riêng: hai khách hàng không thể cùng nhận
`contoso.com`, và nút "Tiếp tục với Contoso Entra" của một khách hàng không có lý do gì xuất hiện trên
màn hình đăng nhập của khách hàng khác.

Đặt `OrganizationId` trên một kết nối và nó sẽ thuộc về tổ chức đó (khi tạo và, với SAML,
khi cập nhật, qua admin API; một tổ chức không tồn tại trả về `400 unknown_organization`):

```json
{
  "ConnectionId": "acme-entra",
  "OrganizationId": "org_7f3a9c",
  "AllowedDomains": ["acme.com"],
  "JitProvisioningEnabled": true
}
```

Có ba điều thay đổi, và không có gì khác thay đổi.

**Nó chỉ được đề xuất khi tổ chức đó được chọn.** Một kết nối theo phạm vi tổ chức không bao giờ xuất hiện trên
màn hình đăng nhập của chính tenant và không bao giờ được tới bởi một request không phân giải ra tổ chức nào,
kể cả request có `login_hint` khớp chính xác với các tên miền của nó.

**Tên miền của nó chỉ được đối chiếu bên trong tổ chức đó.** Một kết nối theo phạm vi tổ chức cố ý
*không* được ghi vào chỉ mục tên miền SSO toàn tenant, nên một tên miền có thể được nhận một lần ở cấp tenant và
một lần cho mỗi tổ chức. Lần nhận thứ hai bên trong cùng một tổ chức vẫn bị từ chối với `domain_claimed`,
trên cả hai giao thức, để một địa chỉ không thể định tuyến tới hai IdP của cùng một tổ chức. Chuyển một kết nối
vào một tổ chức sẽ xóa các dòng chỉ mục của nó; chuyển nó trở lại (gửi `"organizationId": ""` tới endpoint cập nhật
SAML) sẽ đăng ký lại chúng. Route cập nhật OIDC không thay đổi phạm vi, nên phạm vi của kết nối OIDC được đặt lúc tạo hoặc
trong phần khởi tạo `OidcProviders`.

**Mọi người đăng nhập qua nó đều là thành viên của nó.** SAML ACS và callback OIDC đóng dấu
tổ chức của kết nối làm `org_id`, ghi đè `AuthUser.OrganizationId` của chính tài khoản (vốn
là một sản phẩm phụ của việc cấp phát phía downstream chứ không phải một khẳng định về lần đăng nhập này), và tạo một
tư cách thành viên đang hoạt động nếu người dùng chưa có. Một tư cách thành viên **đang được mời** sẽ được chấp nhận: nó trở thành `active` và
giữ nguyên các role, người mời và thời điểm mời, vì IdP của chính tổ chức giờ đã bảo đảm cho
người đó. Mọi tư cách thành viên hiện có khác được giữ nguyên: một dòng `suspended` vẫn bị đình chỉ, nên việc đăng nhập
lại không thể khôi phục quyền truy cập mà quản trị viên đã thu hồi.

### Request dành cho tổ chức nào, trước khi có ai đăng nhập {#which-organization-a-request-is-for-before-anyone-signs-in}

Home-realm discovery phải trả lời câu hỏi này trước khi có người dùng, nên nó được phân giải tách biệt với (nhưng theo
cùng thứ tự như) [bộ chọn sau xác thực](organizations#precedence):

1. **Tham số `organization`** trên request (một slug hoặc một id).
2. **`OAuthClient.RestrictedToOrganizationIds`**, khi nó chứa đúng một mục. Hai mục trở lên không phải là một
   lựa chọn: client phục vụ nhiều tổ chức và request không nêu tổ chức nào.
3. **`ITenantContext.OrganizationId`**: một host ghim một tổ chức cho mỗi request, ví dụ một tên miền tùy chỉnh
   theo từng tổ chức. `null` trong mọi bản triển khai single-tenant.

Tổ chức phải tồn tại và đang được bật, và giới hạn của client phải cho phép nó. Bất cứ điều gì khác
sẽ phân giải thành *không có tổ chức nào* và request tiếp tục trên đường toàn tenant y như trước. Đặc biệt,
một tham số nêu tên một tổ chức mà client bị giới hạn không được dùng sẽ không bị từ chối ở đây:
việc từ chối đã tồn tại sau bước xác thực (`access_denied`), và chuyển nó lên trước màn hình
đăng nhập sẽ thay đổi những request nào mà một bên gọi chưa xác thực có thể phân biệt được.

### `/connect/authorize` làm gì với nó {#what-connectauthorize-does-with-it}

Khi một tổ chức đã được phân giải, và trước mọi quy tắc toàn tenant:

- `idp_hint` nêu tên một trong các kết nối **của nó** sẽ đi thẳng tới kết nối đó. Điều này bao gồm cả SAML, vốn là thứ
  mà đường hint toàn tenant (chỉ OIDC) không với tới được. Một hint nêu tên bất cứ thứ gì khác sẽ đi tiếp xuống bước sau.
- **Đúng một kết nối và không có `login_hint` mâu thuẫn** → đi thẳng tới đó. Một kết nối không liệt kê
  tên miền nào sẽ nhận toàn bộ tổ chức; một kết nối có liệt kê tên miền vẫn được tự động challenge trừ khi
  tên miền của địa chỉ trong hint không nằm trong số đó.
- **Nhiều kết nối** → tên miền email trong hint chọn giữa chúng.
- **Không khớp** → hành vi `login_hint` và thẻ đăng nhập toàn tenant, không thay đổi.

Một [quy tắc đăng nhập](organizations#sign-in-rules) loại một kết nối cũng ngăn hai quy tắc về đúng một kết nối và khớp tên miền chọn kết nối đó, và request đi tiếp như thể không quy tắc nào khớp: quy tắc được áp dụng là quy tắc giữ địa chỉ trong `login_hint`, nếu không có thì là quy tắc của chính tổ chức. `idp_hint` vẫn được làm theo như trước.

Một lần liên kết thất bại và quay về với `error=` trên query sẽ trả lỗi đó cho relying
party thay vì liên kết lại, nên việc tự động challenge không thể lặp vô hạn.

### Ứng dụng đăng nhập nhìn thấy gì {#what-the-login-app-sees}

`/api/auth/providers` và `/api/auth/sso-check` đều nhận một tham số query `organization` (và dự phòng
bằng `ITenantContext.OrganizationId`), được phân giải theo cùng các quy tắc. Khi có một tổ chức:

- `providers` liệt kê các kết nối dạng nút của **tổ chức đó** trước, rồi tới các kết nối của chính tenant. Một kết nối
  chỉ là một nút khi nó không liệt kê `AllowedDomains` nào (và, với OIDC, có `ShowOnLogin` được bật); các kết nối
  định tuyến theo tên miền được tới bằng cách nhập email trước qua `sso-check`. Kết nối theo phạm vi tổ chức bị loại hoàn toàn khỏi danh sách
  khi không phân giải được tổ chức nào, và kết nối của các tổ chức khác không bao giờ được liệt kê.
- `providers` có thêm **`autoChallenge`** khi tổ chức có đúng một kết nối: một bản ghi
  provider đầy đủ (`connectionId`, `name`, `type`, `loginUrl`, `iconUrl`) cho kết nối mà ứng dụng
  nên đi thẳng tới, bỏ qua thẻ đăng nhập. Nó mang toàn bộ bản ghi chứ không chỉ một id trơn vì
  kết nối đó có thể được định tuyến theo tên miền hoặc bị ẩn và vì vậy không có mặt trong `providers`. Trường này
  bị lược bỏ trong các trường hợp khác, và nó chỉ mang tính **gợi ý**: `/connect/authorize` tự thực hiện cùng việc tự động challenge đó,
  nên một ứng dụng bỏ qua nó vẫn tới được cùng IdP.
- `sso-check` đối chiếu tên miền của các kết nối thuộc tổ chức **trước** chỉ mục toàn tenant, và
  rơi xuống chỉ mục đó khi tổ chức không nhận gì cho địa chỉ đó. Một kết nối duy nhất không liệt kê
  tên miền nào sẽ nhận mọi địa chỉ.

### Khi cấp token {#at-token-issuance}

Một phiên được thiết lập qua một kết nối theo phạm vi tổ chức mang tổ chức của nó làm nguồn có độ ưu tiên
cao nhất sau giá trị được mang theo từ một lần refresh (cao hơn tham số `organization` và cao hơn giới hạn của
client) vì đó là nguồn duy nhất đã được *chứng minh*: người dùng đã xác thực tại một IdP thuộc về
đúng tổ chức đó. Một request nêu tên một tổ chức khác bị từ chối với `access_denied` thay vì
lặng lẽ được cấp token cho tổ chức kia. `RequireMembershipForTokens` của tổ chức vẫn được áp dụng, đó là
lý do callback tạo tư cách thành viên.

## Liên quan {#related}

- [Tổ chức](organizations): các bản ghi, tư cách thành viên, claim và quy tắc lựa chọn.
- [Liên kết OIDC](oidc-federation): thiết lập kết nối và mô hình bảo mật.
- [Cấp phát TCC](provisioning): trình xử lý `Try` mà các flow này gọi tới.
- [Giữ phiên liên kết đồng bộ](federated-sessions): thu hồi phiên cục bộ khi upstream thu hồi.
