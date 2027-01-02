---
layout: default
title: Tổ chức
nav_order: 14
locale: vi
---

# Tổ chức

Một tổ chức là một khách hàng bên trong tenant của bạn. Một bản triển khai có thể phục vụ nhiều tổ chức: mỗi tổ chức có danh tính riêng, thành viên riêng, và `org_id` riêng trên các token mà ứng dụng của bạn nhận được.

## Tổng quan {#overview}

Trước khi có tổ chức, bản ghi người dùng mang một chuỗi `OrganizationId` (do cấp phát TCC hoặc do việc gắn SCIM token ghi vào) và chuỗi đó được phát ra dưới dạng claim `org_id`. Không có nơi nào để nói tổ chức đó *là* gì, ai thuộc về nó, hay liệu có thể xác thực với tư cách tổ chức đó hay không.

Một `Organization` cho nó một bản ghi: một id mờ bất biến, một slug bất biến và duy nhất trong tenant, một tên hiển thị, một cờ bật/tắt, một túi metadata, và một phần ghi đè thương hiệu. Một `OrganizationMembership` ghi nhận ai thuộc về tổ chức, và chính nó mới là thứ thực sự cho phép phát hành token cho tổ chức đó.

**Tính năng này dùng để làm gì.** Một ISV có sản phẩm được triển khai riêng cho từng khách hàng (một instance ứng dụng, một cơ sở dữ liệu, được phân giải theo hostname) đăng ký một tenant và một tổ chức cho mỗi khách hàng. Ứng dụng của nó đọc `org_id` từ access token và từ chối mọi thứ không thuộc về instance mà nó đang phục vụ. Quyết định định tuyến mà trước đây ứng dụng tự đưa ra giờ do máy chủ ủy quyền đưa ra, và được chứng minh bằng một claim có chữ ký.

**Tenant vẫn là ranh giới cô lập.** Một khóa ký, một issuer, một user store. Tổ chức phân chia danh tính *bên trong* ranh giới đó; nó không tạo ra ranh giới thứ hai. Hai tổ chức trong cùng một tenant dùng chung một thư mục người dùng, và một người dùng có thể thuộc nhiều tổ chức.

**Chưa được hỗ trợ:**

- **Không có bộ chọn tổ chức.** Một người dùng thuộc nhiều tổ chức, trên một request không nêu tổ chức nào, sẽ nhận `account_selection_required`, một lỗi mà relying party có thể xử lý bằng cách thử lại kèm một tham số. Không có màn hình được host nào yêu cầu họ chọn.
- **Không có quản trị tổ chức được ủy quyền.** Không có quyền nào cho phép quản trị viên của chính khách hàng quản lý thành viên của họ.

## Tạo một tổ chức {#creating-an-organization}

Tổ chức được lưu qua `IOrganizationStore`. Cần có một bản cài đặt lưu trữ bền vững trước khi có thể tạo bất kỳ tổ chức nào. Mặc định dựng sẵn là rỗng và chỉ đọc, và từ chối thao tác ghi bằng một thông báo nêu tên đăng ký còn thiếu. Điều đó là có chủ đích: bản ghi tổ chức quyết định việc phát hành token, và một dictionary cục bộ trong tiến trình sẽ tiếp tục phát token trên mọi node chưa thấy lệnh thu hồi.

Kho tổ chức tự viết phải lưu `Organization.SignInRules`, `Organization.Scim` và `Organization.DomainsCheckedAt` và, trên mỗi miền, `LastConfirmedAt`, `FirstMissedAt`, `LastMissedAt`, `MissedChecks`, `LapsedAt`. Kho tư cách thành viên tự viết phải lưu `GroupRoles`, `NeverAdmitted` của một tư cách thành viên và toàn bộ liên kết `Scim` của nó, trong đó có `TurnedOff` và `RefusedUserName`. Kho token SCIM tự viết phải lưu `ScimToken.OrganizationScoped`: một token theo phạm vi tổ chức được đọc lại mà thiếu trường này sẽ bị từ chối với `401`. Kho nhóm SCIM tự viết phải đặt một `ScimGroup.WriteId` mới ở mọi lần ghi, và lưu nó cùng `ScimGroup.Unconfirmed`.

```csharp
await organizationStore.UpsertAsync(new Organization
{
    Id = "org_7f3a",              // opaque, immutable, emitted as org_id
    Slug = "international-sos",   // tenant-unique, immutable, emitted as org_slug
    DisplayName = "International SOS",
    CreatedAt = DateTimeOffset.UtcNow,
});
```

`Slug` phải khớp `^[a-z0-9](?:[a-z0-9-]{0,62}[a-z0-9])?$`: từ 1 đến 64 ký tự gồm chữ thường, chữ số và dấu gạch nối ở giữa, không có dấu gạch nối ở đầu hoặc cuối. Phải là chữ thường vì tham số `organization` được chuyển thành chữ thường trước khi tra cứu slug, nên một slug có chữ hoa sẽ là một giá trị mà không request nào phân giải được.

`Slug` phải là duy nhất trong tenant, và **id và slug dùng chung một không gian tên**: store từ chối một lần upsert có slug đã thuộc về một tổ chức khác, và cũng từ chối lần upsert có slug trùng với id của một tổ chức khác, hoặc có id trùng với slug của một tổ chức khác. Hai bản ghi cùng trả lời cho một giá trị sẽ khiến tham số `organization` chỉ một tổ chức trong khi mọi id đã lưu lại chỉ một tổ chức khác.

`Id` phải khớp `^[A-Za-z0-9._~-]{1,200}$`: cùng dạng với tham số `organization`, để mọi id luôn có thể được gửi dưới dạng tham số đó. Một id nằm ngoài dạng này là id mà không request nào chọn được, và một client bị giới hạn vào id đó sẽ từ chối mọi request.

`Id` **nên** chứa ít nhất một ký tự mà slug không được phép có: một chữ hoa, `.`, `_` hoặc `~`. Id và slug dùng chung một không gian tra cứu, và một giá trị toàn chữ thường được phân giải theo slug trước, nên một id có dạng giống slug là id mà sau này có thể bị từ chối khi tạo vì ai đó đã chiếm slug đó, còn một id chứa ký tự không hợp lệ cho slug thì không bao giờ gặp chuyện này. Dạng khuyến nghị cho id mới là một giá trị mờ có tiền tố `org_` (`org_7f3a9c`): `_` không hợp lệ cho slug, nên chỉ riêng tiền tố đã bảo đảm điều đó. Không có quy ước nào bị bắt buộc, và các giá trị đang có trong trường này là tùy ý: chúng đến từ phản hồi TCC `/try` của một ứng dụng downstream (`TccProvisioningOrchestrator`) hoặc từ việc người vận hành gắn SCIM token (`ScimToken.OrganizationId`, được `ScimUserEndpoints` gán lên người dùng mới).

Cả `Id` và `Slug` trên thực tế đều bất biến. Các relying party so sánh chúng với instance mà mình đang phục vụ và sẽ ghi cứng chúng, nên thay đổi một trong hai là một sự cố ngừng hoạt động không kèm thông báo lỗi nào. `DisplayName` có thể thay đổi tự do và là thứ được hiển thị trên màn hình.

## Cấp tư cách thành viên {#granting-membership}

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

`Status` là `invited`, `active` hoặc `suspended`. **Chỉ `active` mới cho phép phát hành token.** `OrganizationId` của chính tài khoản không đến từ tư cách thành viên, và một tư cách `invited` không lấy mất gì của nó: người được mời mà tài khoản đã chỉ tới tổ chức vẫn nhận `org_id` (quy tắc 5 bên dưới). Tạm ngưng thay vì xóa sẽ giữ lại hồ sơ ai đã mời ai. Giá trị thứ tư, `removed`, chỉ được ghi bởi một [`DELETE` SCIM](scim#accounts-and-active) từ thư mục của tổ chức, ở nơi mà việc xóa hàng không giữ được người đó ở ngoài. Đây không phải là tư cách thành viên: API thành viên và SCIM không hiển thị nó, và khi thêm người đó qua một trong hai, một hàng mới sẽ được ghi đè lên. Một host tự đọc `IOrganizationMembershipStore` sẽ thấy các hàng này và phải bỏ qua chúng. Khi quản trị viên `DELETE` một hàng `removed` qua API thành viên, câu trả lời là `204` và việc chặn của thư mục được gỡ bỏ: nếu tự động kết nạp đang bật, người đủ điều kiện lại là thành viên ở token tiếp theo. Không có route nào liệt kê các hàng này.

### Lời mời {#invitations}

Một dòng `invited` mang `InvitedByUserId`, `InvitedAt` và các vai trò được đề nghị cho người được mời. API quản trị ghi một dòng như vậy khi mời ai đó vào một tổ chức ([Mời người dùng](#inviting-people)), và một host cũng có thể tự ghi. Thư viện nâng dòng lên `active` (giữ nguyên vai trò, người mời và thời điểm mời, đồng thời đặt `JoinedAt`) trong ba trường hợp:

- **Khi chấp nhận lời mời.** Đặt mật khẩu qua liên kết lời mời sẽ xác nhận địa chỉ email, và hook kích hoạt của thư viện chuyển mọi tư cách thành viên `invited` của người dùng đó sang `active` và ghi `organization.member.joined`.
- **Đăng nhập qua một kết nối SAML hoặc OIDC theo phạm vi tổ chức.** Việc IdP của chính tổ chức đó xác nhận cho người đó đồng nghĩa với chấp nhận lời mời (`FederatedOrganizationBinding`, 0.30.2). Nếu không có điều này, một người được mời chỉ luôn đăng nhập qua SSO sẽ bị phép kiểm tra tư cách thành viên từ chối cấp token.
- **Tư cách thành viên tự động** (bên dưới), khi người dùng đủ điều kiện. Nó chỉ ghi `JoinedAt` khi chính người đó đăng nhập.

Một [thư mục](scim#changing-people) chỉ chuyển địa chỉ của một người khi họ không còn **lời mời đang mở** nào, của bất kỳ tổ chức nào. Lời mời mở từ lúc mời cho đến khi người đó chấp nhận, và được đóng bởi:

- người đó mở một liên kết gửi qua email (xác nhận email, đặt lại mật khẩu hoặc lời mời): mọi lời mời đang mở của tài khoản;
- một lần đăng nhập qua kết nối SAML hoặc OIDC của chính tổ chức: lời mời của tổ chức đó;
- một lần đăng nhập của chính họ mà [tư cách thành viên tự động](#verified-domains-and-automatic-membership) nhận họ vào, hoặc thấy họ đã là thành viên đang hoạt động: lời mời của tổ chức đó;
- quản trị viên thêm thành viên ở trạng thái `active` hoặc đặt họ thành `active`: lời mời của tổ chức đó.

Không thao tác nào của thư mục đóng lời mời (tạo, `active: true`, `PUT`, `PATCH`), việc gỡ thành viên (bởi thư mục hoặc quản trị viên), hay thêm lại cũng không. Khi lời mời còn mở, tư cách thành viên là `invited`, hoặc có `InvitedAt` mà không có `JoinedAt`. Quản trị viên đưa một thành viên đã chấp nhận trở lại `invited` sẽ mở một lời mời mới. `JoinedAt` được xóa trống cho việc đó. Thay đổi tư cách thành viên không ghi nhận gì về địa chỉ, nên việc gửi lại lời mời có giữ mật khẩu, các yếu tố xác thực và đăng nhập bên ngoài của họ hay không tùy vào ghi nhận chấp nhận cho địa chỉ đó (xem bên dưới). Khi một tư cách thành viên có lời mời đang mở không còn nữa, tài khoản ghi lại trong thuộc tính `authagonal:server_record_no_registration_can_write:never_accepted:{organizationId}`. Xóa tổ chức cũng để lời mời của tổ chức đó ở trạng thái mở như vậy, trừ một ngoại lệ, đối với hàng thành viên vẫn còn khi tổ chức bị xóa: nếu tài khoản đã ghi nhận một lần chấp nhận cho địa chỉ hiện tại, hoặc thư mục của một tổ chức đã tạo tài khoản và vẫn còn liên kết với nó, thì không ghi ghi chú nào, ghi chú trước đó của tổ chức ấy bị gỡ, và lời mời đó không còn mở. Nếu không còn hàng nào, ghi chú do một lần gỡ trước đó để lại vẫn được giữ. Một số tài khoản đã được sử dụng: tài khoản có ghi nhận chấp nhận cho địa chỉ hiện tại, tài khoản đã từng đăng nhập (một lần đăng nhập đã ghi nhận hoặc một đăng nhập bên ngoài đã liên kết), hoặc tài khoản mà thư mục của một tổ chức đã tạo và vẫn còn liên kết. Với tài khoản như vậy, ghi chú về một tổ chức sau đó đã bị xóa không còn được tính là một lời mời đang mở, nên nó không ngăn thư mục chuyển địa chỉ. Với mọi tài khoản khác, ghi chú vẫn được tính. Nếu tài khoản không còn chỗ cho ghi chú đó và không còn tư cách thành viên đã gỡ nào được giữ, ghi nhận mất theo tư cách thành viên. Một tài khoản ghi chú tối đa 20 tổ chức: nếu đã ghi chú lời mời đang mở của 20 tổ chức khác, ghi chú lâu nhất sẽ bị bỏ để nhường chỗ cho ghi chú mới.

Dòng `suspended` hoặc `removed` giữ nguyên trạng thái trong mọi trường hợp này: việc chấp nhận chỉ ghi `JoinedAt` lên đó và không đổi gì khác.

### Tên miền đã xác minh và tư cách thành viên tự động {#verified-domains-and-automatic-membership}

`Organization.Domains` chứa các miền email mà tổ chức đã đăng ký, mỗi miền là một `OrganizationDomain { Domain, VerificationToken, CreatedAt, VerifiedAt }`, cùng các giá trị mà việc [kiểm tra lại](#re-checking-a-verified-domain) lưu giữ (`LastConfirmedAt`, `FirstMissedAt`, `LastMissedAt`, `MissedChecks`, `LapsedAt`). Thời điểm lần kiểm tra lại gần nhất tra cứu các đăng ký khỏe mạnh là một ngày duy nhất cho cả tổ chức, `Organization.DomainsCheckedAt`. `Domain` được lưu dưới dạng chữ thường, không có khoảng trắng và không có dấu chấm cuối. API quản trị lưu miền được đăng ký, chứng minh quyền kiểm soát bằng một bản ghi DNS TXT mang `VerificationToken` và đặt `VerifiedAt` ([Xác minh miền](#domain-verification)). Bản ghi phải tiếp tục được công bố, vì nó được [kiểm tra lại](#re-checking-a-verified-domain). Một host có cách kiểm tra riêng có thể ghi nhận miền là đã xác minh bằng `"verified": true`; thao tác này đặt `VerifiedAt` mà không kiểm tra DNS và không giữ `VerificationToken` nào, nên không bản ghi nào bị tra cứu. Host tự đặt `VerifiedAt` thì để trống `VerificationToken` cũng vì lý do đó.

`Organization.AllowAutoMembership` (mặc định tắt) cho phép người dùng tham gia mà không cần lời mời. Khi tổ chức được chọn **một cách tường minh** (một refresh grant được mang theo, tham số `organization`, một kết nối theo phạm vi tổ chức, hoặc một client bị giới hạn vào đúng tổ chức đó) và người dùng chưa có tư cách thành viên đang hoạt động, họ được biến thành thành viên nếu **tất cả** các điều kiện sau đều đúng:

- tổ chức đang được bật và `AllowAutoMembership` đang bật,
- `AuthUser.EmailConfirmed` là true,
- phần email sau ký tự `@` cuối cùng, chuyển thành chữ thường, bằng **chính xác** một tên miền có `VerifiedAt` được đặt và không có `LapsedAt`. Một `acme.com` đã xác minh không chấp nhận `user@eu.acme.com`.

`EmailConfirmed` được tính bất kể địa chỉ được xác nhận bằng cách nào và khi nào: tài khoản đã được xác nhận trước đó, kể cả qua một lần đăng nhập bằng kết nối khác trước khi tổ chức xác minh tên miền, vẫn đủ điều kiện.

Nếu chưa có bản ghi, một bản ghi `active` không có vai trò nào sẽ được tạo; bản ghi `invited` được nâng cấp; bản ghi `suspended` hoặc `removed` không bao giờ bị động tới. Cơ chế này áp dụng tại authorize và ở mọi lần refresh, nên khi cờ đang bật, việc xóa bản ghi của một thành viên đủ điều kiện không ngăn được họ (họ sẽ tham gia lại ở token tiếp theo); hãy tạm ngưng họ thay vào đó. Một tổ chức chỉ được thừa hưởng từ `AuthUser.OrganizationId` không bao giờ tự động kết nạp. Mỗi lần tự động kết nạp được ghi log ở mức Information.

Khi chính người đó đăng nhập (yêu cầu ủy quyền, hoặc một thiết bị họ phê duyệt), việc này chấp nhận [lời mời](#invitations) của họ vào tổ chức, kể cả khi dòng đã là `active`. Lần làm mới và token do quản trị viên yêu cầu không đăng nhập cho ai cả: dòng `invited` vẫn được nâng lên, không có `JoinedAt`, và lời mời vẫn mở cho đến khi họ đăng nhập.

### Tư cách thành viên từ một SCIM token {#membership-from-a-scim-token}

Một token SCIM được cấp với `organizationId` sẽ gắn giá trị đó làm `org_id` trên mọi người dùng mà nó tạo. `POST /api/v1/scim/tokens` từ chối bằng `400 unknown_organization` một `organizationId` không trỏ tới tổ chức nào (bằng `400 invalid_request` nếu sai định dạng), giống như một kết nối SSO, nên token cấp qua API quản trị không bao giờ mang nhãn mà không tổ chức nào liệt kê. Khi id trỏ tới một tổ chức, việc tạo cũng ghi một tư cách thành viên `active` không có vai trò và ghi kiểm toán `scim.organization_member_added`. Một token đã mang sẵn id không trỏ tới đâu vẫn chỉ là một nhãn. Chỉ khi tạo: một lần đồng bộ sau đó không gắn nhãn lại hay thêm thành viên. Xem [SCIM](scim#tagging-a-connectors-users-with-an-organization).

Một token như vậy không bị giới hạn trong tổ chức. Một thông tin xác thực [theo phạm vi tổ chức](scim#organization-scoped-scim) thì bị giới hạn, và cấp phát các thành viên cùng nhóm của tổ chức.

### Liệt kê và xóa {#listing-and-deleting}

`IOrganizationStore.ListPageAsync(cursor, limit)` và `IOrganizationMembershipStore.ListByOrganizationPageAsync(organizationId, cursor, limit)` trả về một trang (`Items` và một `NextCursor` mờ, là null ở trang cuối). `limit` bị kẹp trong khoảng 1..200 và một cursor sai định dạng sẽ ném `ArgumentException`. Cursor dựa trên keyset, nên một bản ghi được thêm hoặc xóa giữa các lần đọc không bao giờ làm lệch hay lặp lại một trang. Cả hai đều có bản cài đặt mặc định dựa trên các phép liệt kê không phân trang, nên một store tùy chỉnh vẫn biên dịch được; các store Azure Table ghi đè chúng bằng một truy vấn khoảng phía máy chủ.

Xóa một người dùng qua `DELETE /api/v1/profile/{userId}` của admin, `DELETE /scim/v2/Users/{id}` của SCIM do một token theo phạm vi client gọi, hoặc đường thu hồi lại của SCIM cũng xóa mọi tư cách thành viên mà người đó nắm giữ (`AccountArtefactPurge.PurgeAsync` với một `IOrganizationMembershipStore`; overload ba store không xóa tư cách thành viên nào). Host có đường xóa riêng cũng phải truyền membership store vào, nếu không các tổ chức sẽ tiếp tục liệt kê thành viên đã bị xóa.

## Quản trị tổ chức qua HTTP {#administering-over-http}

API quản trị (`AdminApi:Enabled`, phạm vi quản trị) quản lý tổ chức, tư cách thành viên, miền và lời mời. Trang [API quản trị](admin-api#organizations) nêu từng yêu cầu, từng trạng thái thành công và từng mã lỗi; tóm tắt:

| Route | Mục đích |
|---|---|
| `GET /api/v1/organizations`, `POST /api/v1/organizations` | Liệt kê (có phân trang) và tạo |
| `GET /api/v1/organizations/{idOrSlug}`, `PUT /api/v1/organizations/{id}`, `DELETE /api/v1/organizations/{id}` | Đọc, cập nhật, xóa (thành viên, các nhóm SCIM của tổ chức và các token SCIM theo phạm vi tổ chức của nó bị xóa cùng) |
| `GET /api/v1/organizations/{id}/members`, `POST /api/v1/organizations/{id}/members`, `PUT /api/v1/organizations/{id}/members/{userId}`, `DELETE /api/v1/organizations/{id}/members/{userId}` | Liệt kê, thêm, đổi trạng thái và vai trò, gỡ |
| `POST /api/v1/organizations/{id}/domains`, `POST /api/v1/organizations/{id}/domains/{domain}/verify`, `DELETE /api/v1/organizations/{id}/domains/{domain}` | Đăng ký, chứng minh và giải phóng một miền email |
| `GET /api/v1/organizations/{id}/events` | Các [sự kiện](#organization-events) đã ghi của tổ chức, mới nhất trước (404 trừ khi sự kiện được bật) |
| `GET /api/v1/organizations/{id}/sign-in-rules`, `PUT /api/v1/organizations/{id}/sign-in-rules`, `DELETE /api/v1/organizations/{id}/sign-in-rules` | Đọc, đặt và xóa quy tắc đăng nhập của tổ chức |
| `GET /api/v1/organizations/{id}/scim`, `PUT /api/v1/organizations/{id}/scim`, `DELETE /api/v1/organizations/{id}/scim` | Đọc, đặt và xóa [cài đặt SCIM](admin-api#scim-settings) của tổ chức |
| `POST /api/v1/organizations/backfill` | Biến các giá trị `OrganizationId` cũ thành tổ chức |
| `GET /api/v1/profile/{userId}/organizations` | Các tổ chức mà một người dùng thuộc về |
| `POST /api/v1/profile/invite`, `POST /api/v1/profile/{userId}/resend-invite` | Mời ai đó qua email, gửi lại lời mời |

Với các kho SQL, DynamoDB và Azure Table của thư viện, một lần cập nhật trùng với việc xóa tổ chức trả về `404 organization_not_found`: nó không ghi lại tổ chức đó.

Một tổ chức bị xóa trong lúc đang thêm ai đó vào thì không giữ lại ai. API thành viên, lời mời, thao tác tạo qua SCIM, tư cách thành viên tự động, kết nối SSO riêng của tổ chức và việc bổ sung dữ liệu (backfill) đều đọc lại tổ chức sau khi dòng được ghi, và lấy lại dòng đó nếu tổ chức không còn. Khi đó API thành viên và lời mời trả lời `404 organization_not_found`, và lời mời xóa tài khoản mà nó đã tạo. Thư mục của tổ chức nhận `404`. Khi tư cách thành viên tự động đang đưa ai đó vào, yêu cầu được trả lời như với một tổ chức không tồn tại. Thao tác tạo qua SCIM của token theo client vẫn tạo tài khoản, không kèm tổ chức. Việc backfill không tính tư cách thành viên đó. Một lần đăng nhập qua kết nối riêng của tổ chức vẫn hoàn tất, nhưng phiên vẫn gắn với tổ chức đó: việc ủy quyền từ chối nó với `access_denied`, như với mọi phiên mà tổ chức của kết nối không còn. Điều tương tự áp dụng cho một kết nối vẫn còn nêu một tổ chức đã bị xóa trước đó, và kết nối này cũng không để lại tư cách thành viên nào.

Một lỗi trả về `{ "error": "<code>", "error_description": "..." }` với `400` (đầu vào không hợp lệ), `404` (không tìm thấy), `409` (xung đột) hoặc `502` (`invite_email_failed`). Một tổ chức là một mục được lưu duy nhất, bao gồm cả miền, metadata và branding, nên tổ chức lớn hơn mức mà storage provider chứa được (trên Azure Tables là 64 KiB trong một property hoặc 1 MiB tổng cộng; trên DynamoDB là 400 KB) sẽ bị `400 organization_too_large`.

## Xác minh miền {#domain-verification}

`POST /api/v1/organizations/{id}/domains` với `{ "domain": "acme.com" }` đăng ký miền, chưa xác minh, và trả về `201` cùng bản ghi cần công bố: `recordName` (`_authagonal-org.acme.com`) và `recordValue` (`authagonal-org-verify=<token>`). Token gồm 256 bit ngẫu nhiên, mỗi lần đăng ký một token. Hãy công bố một bản ghi TXT với tên đó và đúng giá trị đó, rồi gọi `POST /api/v1/organizations/{id}/domains/acme.com/verify`.

Khi khớp, `VerifiedAt` được đặt và `organization.domain_verified` được ghi. Thất bại là `409 verification_failed`, không bao giờ là `200` với `verified: false`, và mô tả của nó nêu tên và giá trị bản ghi cần công bố cùng những gì đã tìm thấy. Xác minh một miền đã xác minh sẽ trả về nguyên trạng, trừ khi miền đã hết hiệu lực: khi đó bản ghi được truy vấn lại, và nếu khớp thì trạng thái hết hiệu lực được gỡ và `organization.domain_recovered` được ghi. Một miền thuộc về tối đa một tổ chức, dù đã xác minh hay chưa (`domain_taken`). Gỡ một miền chấm dứt việc tự động tham gia về sau và không loại ai ra.

Việc đọc DNS đi qua `ITxtResolver` (`Authagonal.Core.Services`): `ResolveTxtAsync(name, ct)` trả về các giá trị TXT được công bố tại một tên, một danh sách rỗng khi máy chủ của tên đó trả lời rằng không có, và ném ngoại lệ khi truy vấn thất bại (được báo là `verification_failed`; nội dung ngoại lệ không bao giờ được trả về). Mặc định đọc DNS thật qua DnsClient và nối các chuỗi ký tự của một bản ghi thành một giá trị. Nó được đăng ký bằng `TryAdd`, nên một resolver bạn đăng ký trước `AddAuthagonal()` (một resolver nội bộ, DNS qua HTTPS) sẽ được ưu tiên. Resolver của riêng bạn không được lưu cache: mỗi lần gọi đều phải hỏi DNS, nếu không một bản ghi đã gỡ vẫn tiếp tục được tìm thấy.

### Kiểm tra lại miền đã xác minh {#re-checking-a-verified-domain}

Một miền có thể đổi chủ, nên bằng chứng không có giá trị mãi mãi. Khoảng mỗi ngày một lần, máy chủ truy vấn lại bản ghi của mọi miền đã xác minh. Một miền là khỏe mạnh khi nó chưa bị thiếu và chưa hết hiệu lực. Các miền khỏe mạnh của một tổ chức không mang `lastConfirmedAt` riêng (xem bên dưới) được tra cứu cùng nhau: khi một miền đến hạn, tất cả được tra cứu trong cùng một lượt chạy. Miền khỏe mạnh có mang giá trị đó thì đến hạn theo ngày ấy và không làm miền nào khác đến hạn. Miền đang thiếu hoặc đã hết hiệu lực đến hạn theo lần thiếu gần nhất của chính nó. Một lần truy vấn kết thúc theo một trong ba cách:

- **Tìm thấy**: bản ghi có mặt và mang token của đăng ký. Không có gì được ghi vào miền khỏe mạnh không có ngày riêng: khi các lần tra cứu của tổ chức đã xong, một lần ghi duy nhất đặt `DomainsCheckedAt` của tổ chức bằng thời điểm chúng bắt đầu, nên một ngày kiểm tra khỏe mạnh là một lần ghi cho tổ chức, dù tổ chức có bao nhiêu miền. Miền khỏe mạnh mà lần kiểm tra không hoàn tất (một lần tra cứu thất bại không được tính, hoặc kho lưu trữ bị lỗi) không giữ chân lần ghi đó: lần ghi cho miền ấy một `LastConfirmedAt` riêng, chính là ngày nó hiển thị trước đó, và nó được tra cứu lại một mình khi đến hạn theo ngày ấy, thường là ở lượt chạy sau. Khi dòng của tổ chức không còn chỗ cho những ngày đó, `DomainsCheckedAt` được ghi mà không kèm chúng, và miền như vậy khi đó được hiển thị là đã xác nhận vào thời điểm của lượt chạy. Khi hơn mười lần kiểm tra của một tổ chức không hoàn tất thì trình phân giải hoặc kho lưu trữ đang lỗi: không có gì được ghi, và lượt chạy sau tra cứu lại tất cả. Cũng không có gì được ghi khi không tìm thấy bản ghi nào, trừ một trường hợp: khi mọi lần kiểm tra đều hoàn tất và có một lần thiếu không còn chỗ trên dòng của tổ chức, `DomainsCheckedAt` vẫn được ghi, để những miền trong số đó không có `lastConfirmedAt` riêng không bị tra cứu lại ở mỗi lượt quét. Khi mọi miền khỏe mạnh đều mang ngày riêng, lần ghi này không được thực hiện. Miền từng bị thiếu hoặc đã hết hiệu lực thì các lần thiếu được xóa và nó nhận một `LastConfirmedAt`, giá trị này được bỏ đi ở lần ghi `DomainsCheckedAt` kế tiếp mà lượt chạy đó tìm thấy bản ghi của nó. Một lượt chạy chỉ tra cứu các miền có ngày riêng, trong một tổ chức còn có các miền khỏe mạnh không có ngày riêng, giữ nguyên `DomainsCheckedAt` và ghi ngày lên những miền nó tìm thấy.
- **Thiếu**: DNS trả lời rằng tên không tồn tại, không có bản ghi TXT, hoặc không bản ghi nào chứa token. Một lần truy vấn thất bại cũng có thể được tính là thiếu (xem bên dưới). Lần thiếu đầu tiên đặt `FirstMissedAt` và cũng lưu trên đăng ký, ở `LastConfirmedAt`, thời điểm tìm thấy bản ghi lần cuối (nếu bản ghi của tổ chức còn chỗ cho giá trị đó); `MissedChecks` đếm số lần thiếu. Miền **hết hiệu lực** (`LapsedAt`) khi bản ghi đã thiếu suốt thời gian ân hạn, mặc định 7 ngày, và ít nhất ba lần kiểm tra không tìm thấy nó. Thời gian ân hạn được tính từ `FirstMissedAt` đến một lần kiểm tra sau cũng không tìm thấy bản ghi, và chỉ tính qua các lần kiểm tra cách nhau không quá thời gian ân hạn, hoặc hai lần `IntervalHours` khi khoảng này dài hơn: nếu lần trượt gần nhất đã lâu hơn thế, `FirstMissedAt` và `MissedChecks` được tính lại từ đầu. Vì vậy, khi các lần kiểm tra một miền cách nhau lâu hơn cả hai khoảng đó, do mỗi lượt chạy xử lý quá ít so với số miền, sẽ không có miền nào hết hiệu lực: hãy tăng `Organizations:DomainRecheck:MaxLookupsPerRun` hoặc thời gian ân hạn. Với lịch quét mặc định và đủ số lần tra cứu mỗi lượt, miền có bản ghi vẫn thiếu sẽ hết hiệu lực trong thời gian ân hạn cộng khoảng hai chu kỳ, và một lượt quét cho mỗi lần kiểm tra, kể từ lần thiếu đầu tiên; phải có ba lần kiểm tra không tìm thấy, dù thời gian ân hạn ngắn đến đâu. Khi `GraceDays` là `0`, ba lần trượt sẽ làm miền hết hiệu lực dù chúng cách nhau bao lâu.
- **Thất bại**: quá thời gian chờ, `SERVFAIL`, `REFUSED`, không có resolver, một phản hồi chuyển tiếp (referral), hoặc bất kỳ điều gì không nói gì về tên đó. Khi đó máy chủ truy vấn một tên đối chứng, `Organizations:DomainRecheck:ControlName` (mặc định `example.com`), tên mà không người đăng ký nào kiểm soát. Nếu tên đối chứng được trả lời thì DNS của máy chủ hoạt động và chỉ tên của miền này bị lỗi: lần kiểm tra được tính là thiếu, với cùng thời gian ân hạn và các dòng kiểm toán. Nếu truy vấn đối chứng cũng thất bại thì không có gì thay đổi và miền vẫn đến hạn, nên một lần chạy sau đó sẽ kiểm tra lại nó. Việc này không có giới hạn thời gian: chừng nào tên đối chứng chưa được trả lời thì một truy vấn thất bại không bao giờ được tính và không miền nào hết hiệu lực vì nó, dù kéo dài bao lâu, và mỗi lần chạy đều ghi log cảnh báo cho từng miền như vậy. Vì vậy, một máy chủ không thể truy vấn DNS sẽ không bao giờ làm một miền hết hiệu lực, và người nắm giữ miền không thể giữ cho bằng chứng cũ còn hiệu lực bằng cách làm hỏng truy vấn. Điểm cuối này chỉ đúng khi resolver đến một lúc nào đó ngừng trả về bản ghi đã hết hạn: một resolver được cấu hình để trả bản ghi hết hạn không giới hạn sẽ tiếp tục trả lời bằng bản ghi cũ khi truy vấn bị hỏng, và bản ghi đó được tính là tìm thấy.

Với miền đã hết hiệu lực, không còn ai tự động gia nhập nhờ địa chỉ của mình, và thư mục của tổ chức cũng không thêm người mới có `userName` thuộc miền đó hoặc một miền con của nó (miền con được xác minh riêng thì được xét theo đăng ký của chính nó). `POST` không áp quy tắc này cho địa chỉ trong `emails`: tài khoản được tạo với địa chỉ thuộc miền đã hết hiệu lực, hoặc nằm ngoài các tên miền đã xác minh của tổ chức, sẽ có địa chỉ đó chưa được xác nhận, trừ khi một ứng dụng cấp phát trả lời `emailVerified`. Còn `PUT` hoặc `PATCH` với `active: true`, cho người chưa phải là thành viên đang hoạt động hoặc bị tạm ngưng, thì áp quy tắc này cả cho địa chỉ hiện tại của tài khoản (xem [SCIM](scim#organization-scoped-scim)). Các kết nối OIDC và SAML riêng của tổ chức vẫn thêm thành viên như trước, dù quy tắc đăng nhập có ghim chúng vào một đối tượng thuê hoặc miền được lưu trữ hay không. Những gì tổ chức đang có được giữ nguyên: tổ chức vẫn giữ miền đó nên không tổ chức nào khác đăng ký được, `VerifiedAt` vẫn còn, và bản thân việc hết hiệu lực không lấy đi gì của các thành viên hiện có: phiên và tư cách thành viên của họ vẫn còn (hai đoạn tiếp theo nêu những gì một lần đổi địa chỉ hoặc đăng nhập về sau vẫn có thể gặp). Công bố lại bản ghi sẽ gỡ trạng thái này ở lần kiểm tra sau, hoặc ngay lập tức bằng `POST /api/v1/organizations/{id}/domains/{domain}/verify`. Token SCIM của tổ chức từ chối thêm, bằng `POST` hay bằng `active: true`, người dùng có `userName` thuộc miền mà chưa phải là thành viên đang hoạt động hoặc bị tạm ngưng, không đưa một tài khoản từ nơi khác vào chỉ vì một địa chỉ thuộc miền, và không xác nhận địa chỉ như vậy. Một thành viên mà thư mục chưa nêu tên sẽ được liên kết với thư mục. Các [quy tắc đăng nhập](#sign-in-rules) trên miền vẫn được áp dụng.

Khi một thư mục chuyển thành viên sang địa chỉ khác trong miền đã hết hiệu lực (email mới, hoặc `userName` mới trong trường hợp tên cũ chính là email), địa chỉ đó ở trạng thái chưa xác nhận vì không có gì bảo chứng cho nó, kể cả khi địa chỉ cũ đã được xác nhận. Như sau mọi [việc đổi địa chỉ](scim#a-change-of-address) của một thư mục, không thứ gì tài khoản có mở được nó cho đến khi địa chỉ mới được chứng minh: đăng nhập bằng mật khẩu trả `403 address_changed`. Một đăng nhập công ty mà tài khoản đã có có thể chứng minh địa chỉ, và địa chỉ vẫn chưa được xác nhận. Khi máy chủ yêu cầu địa chỉ đã xác nhận để đăng nhập, như mặc định, đăng nhập bằng mật khẩu khi đó trả `403 email_not_confirmed` cho đến khi địa chỉ được xác nhận, và liên kết đặt lại mật khẩu gửi đến địa chỉ đó làm được việc này. Lần đăng nhập đầu tiên bằng một đăng nhập mà tài khoản chưa có coi tài khoản là chưa từng xác nhận email: các phương thức đăng nhập của nó [bắt đầu lại từ đầu](self-service-sso#adopting-an-account-that-never-confirmed-its-email).

Kết nối SSO riêng của tổ chức không còn dựa vào một miền đã hết hiệu lực để tiếp nhận [tài khoản thuộc về một tổ chức khác](self-service-sso#an-account-that-belongs-to-another-organization). Vì vậy, thành viên của hai tổ chức có OIDC subject hoặc SAML NameID thay đổi sẽ bị kết nối của tổ chức này từ chối khi miền đã hết hiệu lực, và được chấp nhận khi miền đang được xác minh. Điều này cũng ảnh hưởng đến chính thành viên của tổ chức: một thành viên đang hoạt động, đồng thời thuộc một tổ chức khác và chưa từng đăng nhập qua kết nối này, sẽ bị từ chối với `access_denied`. Khi một [quy tắc đăng nhập](#sign-in-rules) trên miền chỉ cho phép kết nối đó, đăng nhập bằng mật khẩu và đặt lại mật khẩu cũng bị từ chối, nên họ không đăng nhập được cho đến khi bản ghi được tìm thấy lại hoặc quản trị viên liên kết tài khoản ([`POST /api/v1/profile/{userId}/identities`](admin-api)). Một thành viên như vậy mà thư mục của tổ chức đã đổi địa chỉ cũng bị từ chối với đăng nhập mà tài khoản đã có, cho đến khi địa chỉ được [chứng minh](scim#a-change-of-address) bằng cách khác. Một `PUT` hoặc `PATCH` từ thư mục của tổ chức nhằm kích hoạt người có lần tạo chưa bao giờ hoàn tất bị từ chối như một lần tạo, với `400 invalidValue`.

**Hạn chế đã biết.** Trong các kho DynamoDB và Azure Table, một tổ chức là một mục duy nhất có giới hạn kích thước. Tổ chức được lưu sát giới hạn đến mức ngay cả dạng nhỏ nhất của một lần thiếu cũng không vừa (xem bên dưới) sẽ không ghi nhận lần thiếu nào và không hết hiệu lực: mỗi lần chạy tra cứu miền như vậy ghi một cảnh báo rằng không còn chỗ. Hãy làm tổ chức nhỏ lại, một lần chạy sau sẽ ghi nhận.

Token là công khai trong thời gian bản ghi được công bố; đó là giới hạn của mọi bằng chứng qua DNS. Người nắm giữ miền về sau, nếu đã ghi lại token, có thể công bố lại nó: khi đó bản ghi được tìm thấy, và điều này cũng gỡ trạng thái hết hiệu lực. Gỡ miền khỏi tổ chức sẽ chấm dứt đăng ký vĩnh viễn, vì đăng ký lại sẽ tạo token mới. Resolver đệ quy cũng có thể tiếp tục trả lời từ cache của nó cho đến khi TTL của bản ghi kết thúc, nên bản ghi đã gỡ vẫn có thể được tìm thấy trong khoảng thời gian đó. Resolver được cấu hình để trả bản ghi đã hết hạn cũng trả lời quá TTL, và nếu không có giới hạn cho việc đó thì bản ghi cũ có thể được tìm thấy mãi: resolver mà máy chủ dùng phải đặt giới hạn.

Lần thiếu đầu tiên và lúc hết hiệu lực đều được ghi log ở mức cảnh báo và được kiểm toán (`organization.domain_missed`, `organization.domain_lapsed`), còn `organization.domain_recovered` được ghi khi tìm lại được bản ghi. API quản trị trả về `lastConfirmedAt`, `firstMissedAt`, `lastMissedAt`, `missedChecks` và `lapsedAt` của miền, cùng `domainsCheckedAt` của tổ chức. `lastConfirmedAt` là thời điểm tìm thấy bản ghi lần cuối. Ngày mà chính đăng ký mang theo cho biết điều đó, bất kể `domainsCheckedAt` là gì; miền khỏe mạnh không mang ngày nào thì hiển thị `domainsCheckedAt` của tổ chức, hoặc `verifiedAt` của miền nếu muộn hơn. Đăng ký do quản trị viên tạo với `"verified": true` không có mã xác minh, không bao giờ được tra cứu và hiển thị `null`. `verified` vẫn là `true` trên miền hết hiệu lực. Mỗi lần kiểm tra không hoàn tất được đều được ghi log ở mức cảnh báo, kèm tổ chức của miền và thời điểm miền được xác nhận lần cuối. Bản ghi được tìm thấy không chiếm chỗ trên bản ghi của tổ chức, nhưng ghi lại một lần thiếu thì có. Một lần thiếu hoặc việc hết hiệu lực không vừa chỗ được ghi thử thêm một lần ở dạng nhỏ nhất: lần thiếu không kèm `lastConfirmedAt`, còn việc hết hiệu lực chỉ gồm `lapsedAt` và `lastMissedAt`, không có `firstMissedAt`, `missedChecks` và `lastConfirmedAt`. Dạng hết hiệu lực này chiếm ít chỗ hơn lần thiếu đã ghi trước đó, nên miền đã ghi được lần thiếu thì còn chỗ để hết hiệu lực. Khi ngay cả dạng nhỏ nhất của lần thiếu cũng không vừa, nó không được ghi lại và miền không hết hiệu lực cho đến khi có chỗ. `lastConfirmedAt` của nó vẫn là ngày riêng khi đăng ký có mang ngày; khi không mang ngày nào, nó tiếp tục được hiển thị là đã xác nhận vào `domainsCheckedAt` của tổ chức, dù bản ghi của nó không được tìm thấy. Mỗi lượt chạy cảnh báo đích danh tối đa mười miền của một tổ chức mà nó không ghi được lần thiếu, rồi cho biết còn bao nhiêu miền nữa. Khi không còn chỗ ngay cả cho `DomainsCheckedAt`, một cảnh báo cho biết điều đó và các miền được tra cứu lại ở mọi lượt chạy. Hãy xóa các miền không còn cần. Một chỉnh sửa của quản trị viên lưu tổ chức đúng như lúc được đọc, nên chỉnh sửa thực hiện trong khi một lần kiểm tra hoặc `verify` đang được ghi có thể hoàn tác điều vừa ghi: kết quả của một lần kiểm tra sẽ được lần kiểm tra sau ghi lại. Một lần `verify` đầu tiên bị một chỉnh sửa hoàn tác khiến đăng ký ở trạng thái chưa xác minh, và không lần kiểm tra nào xem xét đăng ký chưa xác minh: hãy gọi lại `verify`.

Chỉ đăng ký có cả `VerifiedAt` và `VerificationToken` mới được kiểm tra lại. Nếu host tự đặt `VerifiedAt` trên một đăng ký có token, đăng ký đó được kiểm tra như mọi đăng ký khác: hãy xóa token, hoặc tắt việc kiểm tra lại. Trong các kho SQL, DynamoDB và Azure Table, một dòng tổ chức không đọc được sẽ bị bỏ qua và ghi log, và các miền của nó không được kiểm tra lại cho đến khi dòng đó được sửa.

**Sau khi nâng cấp.** Việc kiểm tra lại được bật mặc định. Một đăng ký do phiên bản trước xác minh được coi là xác nhận lần cuối tại `VerifiedAt`, nên nó được truy vấn ngay sau lần khởi động đầu tiên. Nếu bản ghi TXT của nó đã bị xóa từ đó, khoảng một tuần sau miền sẽ không còn tự động nhận thành viên mới. Để khôi phục, hãy công bố lại bản ghi (API quản trị cho biết `recordName` và `recordValue` của miền). Để tắt, đặt `Organizations:DomainRecheck:Enabled` thành `false`; miền đã hết hiệu lực vẫn giữ trạng thái đó cho đến khi được xác minh lại. Các thiết lập khác nằm ở [Cấu hình](configuration#verified-domain-re-check).

**Ai chạy nó.** `AddAuthagonal` chạy việc kiểm tra lại dưới dạng hosted service trên leader của cụm. Host dựng trên `AddAuthagonalCore`, chẳng hạn host đa tenant, không có dịch vụ này: hãy gọi `OrganizationOperations.RevalidateDomainsAsync(options, cursor, ct)` trên một node, trong scope của từng tenant, và truyền lại `NextCursor` của tenant đó ở lần gọi sau.

Nếu resolver của máy chủ trả lời rằng một tên không tồn tại trong khi nó chỉ đơn giản là không phục vụ tên đó (DNS split-horizon hoặc DNS lọc), điều đó được tính là thiếu: hãy đăng ký `ITxtResolver` của riêng bạn, hoặc tắt việc kiểm tra lại. Tên đối chứng phải là tên mà việc truy vấn nó sẽ thất bại mỗi khi máy chủ không kết nối được tới DNS chứa các miền đã đăng ký. Chỉ thay đổi `Organizations:DomainRecheck:ControlName` khi resolver của máy chủ trả lời cho các miền đã đăng ký nhưng không trả lời cho `example.com`. Một tên chỉ do resolver nội bộ phục vụ sẽ vẫn được trả lời trong khi mọi miền công khai đều thất bại, và các miền đó sẽ hết hiệu lực.

Trong khi nâng cấp cuốn chiếu, một node cũ lưu tổ chức sẽ làm mất các trường mới. Khi đó thời gian ân hạn bắt đầu lại, và miền đã hết hiệu lực lại nhận thành viên cho đến khi hết hiệu lực lần nữa. Các node cũ bỏ qua trạng thái hết hiệu lực.

**Đã xác minh mà không cần bằng chứng DNS.** Một host đã có bằng chứng riêng về một miền, hoặc đang đưa các miền đã xác minh từ hệ thống khác vào, sẽ bỏ qua bản ghi TXT: `POST /api/v1/organizations/{id}/domains` với `{ "domain": "acme.com", "verified": true }` ghi nhận yêu cầu là đã xác minh ngay, dù là yêu cầu mới hay yêu cầu chưa xác minh đã có, và đặt `VerifiedAt`. Miền của một tổ chức khác vẫn trả về `409 domain_taken`, và nếu không có cờ này thì yêu cầu vẫn chưa được xác minh. Dòng kiểm toán là `organization.domain_added` (yêu cầu mới) hoặc `organization.domain_verified` (yêu cầu đã có); phần chi tiết kết thúc bằng `proof=none`. Đăng ký này không giữ mã xác minh nào, nên không có bản ghi nào phải công bố và việc kiểm tra lại không động đến nó. Một đăng ký đã được xác minh vẫn giữ mã của nó và vẫn được kiểm tra lại, và `"verified": true` không gỡ được trạng thái hết hiệu lực. Với đăng ký không có mã, `recordValue` là chuỗi rỗng; `verify` trên một đăng ký như vậy mà chưa xác minh hoặc đã hết hiệu lực sẽ cấp mã cho nó trước, rồi trả về `409 verification_failed` kèm bản ghi cần công bố.

### Tên miền đã xác minh có ý nghĩa gì với đăng nhập một lần {#what-a-verified-domain-means-for-single-sign-on}

Một tên miền đã xác minh do tổ chức của nó nắm giữ. Một kết nối SSO thuộc về tổ chức **khác** không thể
tiếp nhận tài khoản ở tên miền đó hoặc tạo một tài khoản. Một kết nối cấp tenant có `AllowedDomains` liệt kê
tên miền thì tiếp nhận tài khoản đã tồn tại và tạo tài khoản đã xác nhận. Một kết nối cấp tenant không có
`AllowedDomains` không tiếp nhận tài khoản nào ở đó, và tạo người dùng chưa biết với email chưa xác nhận. Một tài
khoản đã được liên kết với một subject upstream không bị xét lại, trừ khi [việc đổi địa chỉ](scim#a-change-of-address) của một thư mục chưa được chứng minh. Quy tắc đầy đủ nằm ở
[Tên miền mà một tổ chức đã xác minh](self-service-sso#domains-an-organization-has-verified).

Một tên miền chưa tổ chức nào xác minh thì không được bảo vệ: đăng ký nó mà không xác minh không thay đổi gì về
việc kết nối nào được phép đại diện cho nó. Dù vậy, kết nối riêng của một tổ chức vẫn không tiếp nhận ở đó
[tài khoản thuộc về một tổ chức khác](self-service-sso#an-account-that-belongs-to-another-organization).

## Backfill {#backfill}

Trước khi có tổ chức, `AuthUser.OrganizationId` là văn bản tự do. `POST /api/v1/organizations/backfill` nhóm người dùng theo đúng chuỗi đó và tạo một tổ chức cho mỗi giá trị riêng biệt, với một tư cách thành viên `active` (không có vai trò) cho từng người dùng. Slug là giá trị đó viết thường, mỗi chuỗi ký tự khác được rút gọn thành một dấu gạch ngang (`-2`, `-3`, v.v. nếu trùng), tên hiển thị là chính giá trị đó, và tổ chức được đánh dấu bằng khóa metadata `legacyOrganizationId`. Phần thân là `{ "dryRun": true }`; **chạy thử là mặc định**, kể cả khi không có thân, và không ghi gì.

Chạy lại là an toàn (idempotent): một tổ chức đã được đánh dấu cho một giá trị sẽ được dùng lại, kể cả sau khi đổi tên, và người dùng đã có tư cách thành viên được tính vào `usersSkipped`. Phản hồi gồm `dryRun`, `organizationsCreated`, `membershipsCreated`, `usersSkipped`, `organizations` (50 tổ chức đầu tiên, mỗi tổ chức có `legacyValue`, `slug` và `users`) và `truncated`. Một lần chạy quét tối đa 50.000 người dùng; `truncated: true` nghĩa là cần chạy lại. Một lần chạy thật ghi `organization.backfill`.

## Mời người dùng {#inviting-people}

`POST /api/v1/profile/invite` nhận `email` (bắt buộc), `firstName`, `lastName`, `locale`, `organizationId` và `organizationRoles`. Nó tạo tài khoản ngay, chưa xác nhận và chưa có mật khẩu dùng được, rồi gửi một liên kết qua email; phản hồi là `200` với `{ "userId", "email" }`. Với `organizationId`, nó cũng ghi một tư cách thành viên `invited` kèm vai trò, `InvitedByUserId` (quản trị viên đang gọi) và `InvitedAt`, và email nêu tên tổ chức cùng thương hiệu của tổ chức ([Thương hiệu](branding#organisation-branding-in-invitation-emails)). Mọi thứ liên quan đến tổ chức được kiểm tra trước khi tài khoản tồn tại, nên một lời mời bị từ chối không để lại người dùng mồ côi. Chỉ có thể mời tài khoản mới: một địa chỉ đã tồn tại là `409 user_already_exists`, và người dùng đã có được thêm bằng `POST /api/v1/organizations/{id}/members`.

Liên kết mang một grant `password_reset` dùng một lần, thời hạn bảy ngày, được `POST /api/auth/reset-password` hiện có đổi; không có endpoint đổi thứ hai. Đặt mật khẩu sẽ xác nhận địa chỉ và kích hoạt `IAuthHook.OnEmailConfirmedAsync`, và hook kích hoạt của chính thư viện chuyển mọi tư cách thành viên `invited` của người dùng sang `active` (giữ nguyên vai trò, người mời và thời điểm mời, đồng thời đặt `JoinedAt`) và ghi `organization.member.joined`, với thành viên mới là tác nhân. Dòng `suspended` hoặc `active` không bị đụng tới, lỗi kho lưu trữ được ghi log và không bao giờ làm việc xác nhận thất bại, và hook là idempotent. Nó chạy ở bất cứ nơi nào thư viện kích hoạt `OnEmailConfirmedAsync`, dù host của bạn đăng ký những hook nào.

`POST /api/v1/profile/{userId}/resend-invite` tạo một liên kết mới và gửi đi: `404 user_not_found`, `400 already_accepted` sau khi địa chỉ đã được xác nhận (hãy dùng đặt lại mật khẩu; thư này chỉ được gửi cho tài khoản có mật khẩu), và `502 invite_email_failed` khi việc gửi ném ngoại lệ. Tài khoản mà [một thư mục đã đổi địa chỉ](scim#a-change-of-address) không được tính là đã xác nhận hay đã chấp nhận cho đến khi địa chỉ mới được chứng minh: liên kết được gửi, và những gì tài khoản có bị gỡ trước. Khi không mật khẩu nào đăng nhập được ở địa chỉ mới vì tên miền của nó được định tuyến đến một kết nối, thay vào đó phản hồi là `409 address_confirmation_required`, và không có gì bị gỡ: hãy [xác nhận địa chỉ](scim#what-an-administrator-can-do). Mọi tài khoản chưa được xác nhận đều nhận cùng phản hồi đó khi một [quy tắc đăng nhập](#sign-in-rules) trên tên miền của địa chỉ loại mật khẩu ra, vì liên kết đặt mật khẩu và việc đó bị từ chối ở đấy: không có gì bị gỡ và không thư nào được gửi. Lời mời đầu tiên dễ tính hơn: một lần gửi thất bại chỉ được ghi log, và người dùng cùng liên kết vẫn tồn tại vì lời mời có thể được gửi lại. Một lời mời gửi lại nêu tên tổ chức khi người dùng có đúng một tư cách thành viên `invited`. **Hãy kiểm tra trước khi gửi lại tới một địa chỉ chưa từng được xác nhận:** trừ khi tài khoản đã ghi nhận một lần chấp nhận cho địa chỉ hiện tại của nó, việc gửi lại trước hết sẽ xóa mật khẩu, đăng nhập bên ngoài, yếu tố thứ hai, phiên và grant của tài khoản (trừ các liên kết mật khẩu và liên kết mời đã gửi), và người dùng phải thiết lập lại qua liên kết mới. Một lần chấp nhận được ghi nhận cho đúng một địa chỉ, dưới dạng giá trị băm (digest) của địa chỉ đó, và chỉ có hiệu lực khi tài khoản còn giữ địa chỉ ấy: tài khoản được chuyển sang địa chỉ khác phải chấp nhận lại, còn tài khoản chuyển về địa chỉ cũ chỉ được công nhận lại nếu trong thời gian đó không có gì được ghi nhận cho địa chỉ khác, vì mỗi tài khoản chỉ giữ một bản ghi như vậy. Việc này được ghi nhận khi liên kết xác nhận hoặc liên kết mật khẩu gửi qua thư được mở (chấp nhận lời mời là mở một liên kết như vậy), khi quản trị viên xác nhận địa chỉ (`POST /api/v1/profile/confirm-email`, hoặc `emailConfirmed: true` trên `PUT /api/v1/profile`), khi đăng nhập qua một kết nối được tin cậy cho địa chỉ mà tài khoản đang có (khi lần đăng nhập khẳng định địa chỉ đó, nhà cung cấp không báo `email_verified: false` và tên miền không được định tuyến sang kết nối khác), và khi một địa chỉ đã xác nhận bị mất trạng thái đó: do `emailConfirmed: false`, do thư mục đổi tên, hoặc do nhập hay di chuyển dữ liệu. Thêm ai đó vào tổ chức, hay đặt một tư cách thành viên thành hoạt động, không nói gì về địa chỉ và không ghi nhận gì. Một lần gửi lại phát hiện rằng trong lúc nó đang chạy đã có bản ghi như vậy, hoặc địa chỉ đã được xác nhận, sẽ trả lời `already_accepted` và không gửi thư nào. Người chấp nhận sau lần ghi cuối cùng của việc gửi lại vào tài khoản vẫn giữ những gì đã dùng để chấp nhận, và thư vẫn được gửi đi. Việc xóa đã bắt đầu thì được làm cho xong: mật khẩu đặt bằng cách mở liên kết gửi qua thư được giữ lại, còn lần đăng nhập ghi nhận việc chấp nhận sau khi mật khẩu đã bị xóa và trước khi các đăng nhập bên ngoài bị gỡ thì không giữ được cả hai, và khi gửi lại lời mời lần nữa, một liên kết được gửi đi và không có gì bị xóa. Không bản phát hành nào trước đây ghi thông tin này, nên tài khoản từ bản trước mà vẫn chưa xác nhận thì không có: gửi lại sẽ bắt đầu tài khoản lại từ đầu, và người đó chấp nhận lại từ thư. Trong đó có người được mời trên v0.32.0 và chỉ chấp nhận bằng cách đăng nhập qua kết nối OIDC hoặc SAML của tổ chức, chưa từng mở liên kết được gửi, trừ khi một lần đăng nhập sau khi nâng cấp đã ghi nhận địa chỉ của họ như mô tả ở trên (đăng nhập không ghi nhận gì nếu kết nối không được tin cậy cho địa chỉ đó, hoặc nhà cung cấp khẳng định một địa chỉ khác); tài khoản đã chấp nhận bằng liên kết rồi bị quản trị viên đặt địa chỉ thành chưa xác nhận; và tài khoản được nhập vào hoặc do quản trị viên tạo mà chưa từng được xác nhận, kể cả khi đang dùng hằng ngày. Để tài khoản như vậy giữ được những gì đang có, đừng gửi lại trước: hãy để quản trị viên đánh dấu địa chỉ là đã xác nhận bằng `emailConfirmed: true` trong `PUT /api/v1/profile`. Nếu một thư mục đã đổi địa chỉ, cùng request đó còn phải gửi địa chỉ mới trong `email`. Khi đó gửi lại trả về `already_accepted` và không xóa gì. Nếu tài khoản có mật khẩu và không có [quy tắc đăng nhập](#sign-in-rules) nào trên miền của địa chỉ cấm dùng mật khẩu, người dùng có thể đặt lại mật khẩu thay cho cách đó, và liên kết này sẽ ghi nhận việc chấp nhận (trên tài khoản có địa chỉ đã đổi chưa được chứng minh, việc đặt lại gỡ những gì tài khoản có); nếu không thì không có gì được gửi. Liên kết mời đã gửi trước đó vẫn dùng được chừng nào tài khoản còn giữ địa chỉ mà liên kết được gửi tới.

Email đi qua `IEmailService.SendUserInviteEmailAsync(toEmail, tenantName, acceptUrl, locale, ct, organization)`, một thành viên interface có triển khai mặc định, phần thân của nó gửi email đặt lại mật khẩu kèm liên kết chấp nhận, nên host có `IEmailService` riêng vẫn gửi đi một liên kết dùng được; hãy ghi đè để gửi lời mời của riêng bạn. Bộ gửi tích hợp soạn lời mời bằng ngôn ngữ của quản trị viên đang mời khi thư viện có ngôn ngữ đó (`Accept-Language` đầu tiên nó nhận ra, nếu không thì `locale` của yêu cầu), nếu không thì bằng ngôn ngữ của người được mời, và nếu không nữa thì bằng tiếng Anh.

`IInviteLinkBuilder` (`Authagonal.Core.Services`) quyết định liên kết trỏ tới đâu: `Task<string> BuildAcceptUrlAsync(string token, Organization? organization, CancellationToken ct = default)`. Mặc định trả về `{issuer}/accept-invite?p=<token>`, kèm `&organization=<slug>` cho lời mời vào một tổ chức, cả hai đều được escape. Hãy đăng ký của bạn trước `AddAuthagonal()` (được thêm bằng `TryAdd`) để phục vụ trang ở nơi khác, chẳng hạn miền riêng của một tổ chức; lời mời và việc gửi lại đều dựng mọi liên kết qua nó.

## Trang chấp nhận lời mời {#the-accept-invite-page}

Ứng dụng đăng nhập phục vụ `/accept-invite` ở gốc của host, ngoài đường dẫn gốc `/login`, và SPA fallback của máy chủ độc lập phục vụ nó. Trang đọc token từ `p`, yêu cầu nhập mật khẩu mới hai lần, kiểm tra theo chính sách mật khẩu và gửi tới `/api/auth/reset-password`. Khi liên kết có `organization`, trang nêu tên tổ chức đó: bằng tên hiển thị nếu dữ liệu khởi động của host (`getOrganization()`) có cùng tổ chức đó, nếu không thì bằng slug trong liên kết, đây là những gì máy chủ độc lập hiển thị. Một liên kết không có token hiển thị thông báo «không hợp lệ hoặc đã hết hạn» và không có biểu mẫu; một token không rõ hay đã hết hạn hiển thị cùng thông báo khi mật khẩu được gửi đi. Một mật khẩu bị máy chủ từ chối (`weak_password`) hiển thị thông báo của máy chủ. Văn bản có đủ mười một ngôn ngữ. Host dựa trên gói npm nhập `AcceptInvite` từ `@authagonal/login` và gắn nó tại `/accept-invite`.

## Gọi các dịch vụ từ mã {#calling-the-services-from-code}

Các endpoint rất mỏng: `OrganizationOperations` và `UserInviteOperations` (`Authagonal.Server.Services`, đăng ký theo scope và `TryAdd`) nắm từng quy tắc, từng mã lỗi và từng dòng kiểm toán, nên một bề mặt riêng của host (một route cổng thông tin, một công cụ) có thể gọi chúng và ghi đúng những dòng đó. `OrganizationOperations` có `ListPageAsync`, `GetAsync`, `CreateAsync`, `UpdateAsync`, `DeleteAsync`, `ListMembersPageAsync`, `AddMemberAsync`, `UpdateMemberAsync`, `RemoveMemberAsync`, `AddDomainAsync`, `VerifyDomainAsync`, `RemoveDomainAsync`, `ListUserOrganizationsAsync` và `BackfillAsync`; `UserInviteOperations` có `InviteAsync` và `ResendInviteAsync`. `OrganizationScimOperations` có `GetSettingsAsync`, `SetSettingsAsync` và `ClearSettingsAsync`. Chúng nhận tác nhân kiểm toán dưới dạng chuỗi và không dùng kiểu HTTP nào; ai được gọi chúng (ai được mời vào tổ chức, một lời mời được gửi lại thường xuyên đến đâu) là chính sách của host.

Mỗi hàm trả về `OperationResult<T>`: `Outcome` (`Ok`, `Invalid`, `NotFound`, `Conflict` hoặc `Failed`), `Value`, `Error` (mã), `Message`, `Fields` và `Succeeded`. API quản trị ánh xạ các kết quả sang `400`, `404`, `409` và `502`. Một danh sách trả về `ResultPage<T>` (`Items` và `NextCursor`). `ListUserOrganizationsAsync` và `BackfillAsync` trả về giá trị trực tiếp.

## Quy tắc đăng nhập {#sign-in-rules}

Một tổ chức có thể quy định thành viên của mình được đăng nhập bằng những phương thức nào. Quy tắc là `Organization.SignInRules`; nó được đặt qua HTTP ([API quản trị](admin-api#sign-in-rules)) và được lưu cùng tổ chức trong mọi kho lưu trữ. Null nghĩa là không có quy tắc: mọi phương thức mà host cung cấp đều được phép, như trước khi thuộc tính này tồn tại, và một dòng được ghi trước đó được đọc là null. Một host không đặt quy tắc nào và không cung cấp `registrationDomains` sẽ không thấy phản hồi nào thay đổi.

```json
{
  "methods": ["password", "entra"],
  "tenantPins": { "entra": ["a-tenant-guid"] },
  "hostedDomainPins": ["google"]
}
```

- `methods` liệt kê những gì được phép: `password`, `passkey` hoặc id của một kết nối OIDC hay SAML, ở cấp tenant hoặc riêng của tổ chức. Các đăng nhập Microsoft, Google và Apple của host là kết nối OIDC, nên được gọi bằng các id mà host đã đặt cho chúng (`entra` và `google` ở trên chỉ là ví dụ). Cần ít nhất một phương thức.
- `tenantPins` gán cho một kết nối OIDC trong `methods` các id tenant Entra mà nó chấp nhận: đăng nhập qua kết nối đó chỉ thành công nếu `tid` của id_token là một trong số đó (không phân biệt hoa thường). Các tenant được nêu trong quy tắc và không bao giờ được tra cứu.
- `hostedDomainPins` liệt kê các kết nối OIDC trong `methods` chỉ chấp nhận id_token có `hd` là một trong các miền đã xác minh của tổ chức. Tài khoản Google cá nhân không có `hd` và bị từ chối.

Một pin đọc một claim của id_token, nên chỉ kết nối OIDC mới có thể mang pin: pin trên kết nối SAML cho `400 invalid_pin`. Chuyển một kết nối sang tổ chức khác trên thực tế sẽ loại nó khỏi quy tắc của tổ chức đầu tiên, và việc đăng nhập qua nó bị từ chối đối với các địa chỉ của tổ chức đó, vì vậy hãy đặt quy tắc mới trước.

### Quy tắc nào áp dụng cho một địa chỉ {#which-rule-holds-an-address}

Một địa chỉ thuộc quy tắc của tổ chức có miền **đã xác minh** khớp dài nhất với miền của địa chỉ, duyệt các nhãn từ phải sang trái: `p@eng.acme.com` thuộc `eng.acme.com` đã xác minh trước khi thuộc `acme.com` đã xác minh. Chỉ tổ chức có quy tắc mới tham gia, miền chưa xác minh không bao phủ ai, và quy tắc có hiệu lực dù tổ chức có được bật hay không. Địa chỉ không có quy tắc thì không bị hạn chế.

Mỗi tiến trình giữ một ảnh chụp các quy tắc và miền đã xác minh của các tổ chức và dựng lại khi nó cũ hơn `Cache:SignInRulesCacheSeconds` (mặc định `30`, xem [Cấu hình](configuration)); giữa hai lần dựng lại, một lần đăng nhập không đọc kho tổ chức. Một lần ghi của tiến trình này vào tổ chức sẽ bỏ ảnh chụp ngay lập tức; thay đổi từ một instance khác xuất hiện trong khoảng thời gian đó. Nếu việc dựng lại thất bại, lần đăng nhập cần nó sẽ thất bại, thay vì bị xét như không có quy tắc nào.

### Một lời từ chối nói gì {#what-a-refusal-says}

Một phương thức mà quy tắc không cho phép bị từ chối với mã `sign_in_method_not_allowed` và một `error_description` nêu các phương thức được phép bằng tên hiển thị: "Your organization requires you to sign in with Acme Entra, a passkey or your email and password." (phản hồi của API bằng tiếng Anh). Các kết nối đứng trước, rồi passkey, rồi mật khẩu. Một kết nối được quy tắc cho phép nhưng token của nó không đến từ tenant hay miền được lưu trữ đã ghim (hoặc không mang `tid` hay `hd`) bị từ chối với `sign_in_account_not_managed` và "Your organization requires you to sign in with your organization's Acme Entra account.". Các phản hồi có `allowedMethods`, và ứng dụng đăng nhập hiển thị bản dịch riêng của mã. Xem [API xác thực](auth-api#sign-in-rule-refusals).

### Quy tắc được áp dụng ở đâu {#where-a-rule-is-enforced}

| Lối vào | Được tính là | Lời từ chối là |
|---|---|---|
| `POST /api/auth/login` | `password` | `403`, sau bước kiểm tra `sso_required` và trước bước kiểm tra mật khẩu, nên mật khẩu sai nhận cùng phản hồi với mật khẩu đúng |
| `POST /api/auth/mfa/passwordless/complete` | `passkey` | `403`, sau bước kiểm tra `sso_required` |
| Callback OIDC | kết nối, cùng các pin `tid` và `hd` của nó | một chuyển hướng mang theo lỗi, đến ứng dụng đăng nhập dưới dạng `?error=<code>` (đến chính ứng dụng sau `idp_hint`, hoặc khi lần đăng nhập được định tuyến đến kết nối của một tổ chức), trước khi tạo người dùng just-in-time |
| ACS của SAML | kết nối | cùng chuyển hướng đó, trước khi tạo người dùng |
| `POST /api/auth/register` | `password` | `409 sso_required` hướng tới kết nối khi chỉ có đúng một phương thức bên ngoài được phép, nếu không thì `403` |
| `POST /api/auth/forgot-password`, `POST /api/auth/reset-password` | `password` | `403`, và không có email nào được gửi |

Quy tắc được tìm theo địa chỉ của người dùng đã lưu khi có, nếu không thì theo địa chỉ mà lần đăng nhập mang theo; một lời từ chối không để lại gì: không có người dùng, không có phiên. Việc đặt lại mật khẩu được kiểm tra khi dùng token: liên kết đặt lại hoặc lời mời gửi trước quy tắc sẽ bị từ chối sau quy tắc, mật khẩu không đổi và token không bị tiêu hao. Chấp nhận lời mời đi qua việc đặt lại mật khẩu, nên quy tắc cũng bao phủ người được mời.

Quy tắc cũng áp dụng cho tài khoản có [địa chỉ đã đổi](scim#a-change-of-address) chưa được chứng minh. Khi quy tắc loại mật khẩu, không có liên kết đặt lại nào được gửi và lần đăng nhập công ty hoặc bằng passkey bị từ chối báo `address_changed_contact_admin`: một đăng nhập công ty chứng minh địa chỉ, hoặc quản trị viên xác nhận nó.

### Phiên được kiểm tra lại {#a-session-is-checked-again}

Một phiên nhớ cách nó được đăng nhập: cookie của nó mang một claim `sign_in_method` (`password`, `passkey`, id kết nối, hoặc `urn:authagonal:admin-token` trên token do quản trị viên phát hành; một kết nối có id là `password` hoặc `passkey` thì mang `urn:authagonal:connection:password` hoặc `...:passkey`, không danh sách nào của quy tắc nêu tên, nên quy tắc từ chối nó và nó không bao giờ được tính là phương thức tích hợp sẵn) không bao giờ đi vào token nào. Bước MFA hoàn tất một lần đăng nhập giữ nguyên phương thức mà nó hoàn tất, nên đăng nhập bằng mật khẩu hoàn tất bằng TOTP vẫn là `password`. Một cookie có trước claim được tính là kết nối của `upstream_connection_id` nếu có, nếu không thì là `password`.

- **Tại `/connect/authorize`**, một phiên cookie mà quy tắc không còn cho phép phương thức của nó, hoặc `tid` hay `hd` liên kết không còn qua được pin, sẽ bị đăng xuất và coi như chưa đăng nhập: `login_required` với `prompt=none`, nếu không thì ứng dụng đăng nhập, với địa chỉ của người dùng làm `login_hint` khi yêu cầu không có. Phiên có phương thức vẫn hợp lệ thì không bị động đến. Một host phục vụ authorize từ `Authagonal.Protocol` nhận cùng phản hồi từ `UserStoreOidcSubjectResolver.ResolveAsync`, hàm từ chối bằng `OidcRejection.LoginRequired`.
- **Khi refresh**, `ResolveRefreshAsync` từ chối bằng `OidcRejection.AccessDenied`; điều này từ chối lần refresh đó (`400 invalid_grant`) mà không thu hồi grant, nên phiên quay lại khi quy tắc cho phép lại phương thức của phiên. Phương thức đi theo grant dưới dạng `OidcSubject.SignInMethod`, còn `tid` và `hd` liên kết mà các pin đọc đi kèm bên cạnh dưới dạng `OidcSubject.SignInTenantId` và `OidcSubject.SignInHostedDomain`, không cái nào được đưa vào token. Grant thiết bị kế thừa giá trị của phiên phê duyệt nó.
- **Khi phê duyệt thiết bị** (`POST /api/auth/device/approve`), phiên cookie phê duyệt được kiểm tra như tại `/connect/authorize`: phiên có phương thức hoặc pin không còn hợp lệ sẽ bị đăng xuất và trả lời `401 not_authenticated`, như với người gọi không có phiên, và mã thiết bị vẫn chưa được phê duyệt.
- **Token do quản trị viên phát hành** (`POST /api/v1/token`) được đánh dấu `urn:authagonal:admin-token` và được miễn: không ai đăng nhập, nên không có gì để kiểm tra.

Việc đổi mã không được kiểm tra lại, vì mã do một authorize vừa kiểm tra phát hành.

### Miền đăng ký {#registration-domains}

Một kết nối OIDC hoặc SAML cấp tenant có thể cung cấp `registrationDomains`, các miền email mà chủ sở hữu được hướng tới nó khi đăng ký. Nhờ vậy, một chính sách như "toàn bộ nhân viên công ty này đăng ký bằng kết nối Microsoft" trở thành cấu hình (`["acme.com", "acme.co.uk"]`). Nó chỉ áp dụng khi đăng ký và sau các quy tắc của tổ chức: quy tắc của tổ chức quyết định trước, và một quy tắc cho phép mật khẩu để địa chỉ đăng ký bất kể kết nối nói gì. Một miền được liệt kê bao phủ các miền con của nó, khớp dài nhất thắng, và khác với `allowedDomains`, nó không bao giờ từ chối đăng nhập bằng mật khẩu. Phản hồi là `409 sso_required` của chính lần đăng nhập, với một `redirectUrl` mang địa chỉ dưới dạng `loginHint`. Kết nối riêng của tổ chức không thể mang miền nào (`400 invalid_request`).

### Truy vấn sign-in-methods {#the-sign-in-methods-lookup}

`GET /api/auth/sign-in-methods?email=` là ẩn danh và trả lời địa chỉ được dùng những phương thức nào, để ứng dụng đăng nhập chỉ hiển thị những phương thức đó, kèm thông báo rằng tổ chức giới hạn cách thành viên đăng nhập. Nó chỉ đọc miền của địa chỉ và không bao giờ cho biết tài khoản có tồn tại hay không. Xem [API xác thực](auth-api#sign-in-methods).

Các endpoint ở đây cũng mỏng như vậy: `OrganizationSignInRulesOperations` có `GetSignInRulesAsync`, `SetSignInRulesAsync` và `ClearSignInRulesAsync`, còn `AddDomainAsync` nhận một `verified` tùy chọn. `SignInRuleService` là nơi duy nhất mà mọi lối vào hỏi: `FindAsync`, `EvaluateAsync` và `EvaluateRegistrationAsync` đánh giá, còn `GetSignInMethodsAsync` trả lời truy vấn. Một host ghi tổ chức bằng đường khác thì gọi `Invalidate()` hoặc chờ ảnh chụp cũ đi.

## Hành động kiểm toán {#audit-actions}

Mỗi lần ghi đi qua `IAuditLogger`, với loại thực thể `organization` (`user` ở hai hành động cuối) và subject của quản trị viên đang gọi làm tác nhân (việc [kiểm tra lại](#re-checking-a-verified-domain) ghi dưới tên `system:domain-recheck`).

| Hành động | Được ghi khi | Chi tiết |
|---|---|---|
| `organization.created` | tổ chức được tạo | slug |
| `organization.updated` | tổ chức được cập nhật | slug |
| `organization.deleted` | tổ chức bị xóa | slug |
| `organization.member.added` | thành viên được thêm | `user=<userId>` |
| `organization.member.updated` | trạng thái hoặc vai trò của thành viên thay đổi | `user=<userId>` |
| `organization.member.removed` | thành viên bị gỡ | `user=<userId>` |
| `organization.member.invited` | một lời mời tạo tư cách thành viên `invited` | `user=<userId>` |
| `organization.member.joined` | tư cách `invited` chuyển sang `active` khi xác nhận email (tác nhân là người dùng) | `user=<userId>` |
| `organization.domain_added` | một miền được đăng ký | `domain=<domain>` |
| `organization.domain_verified` | một miền được chứng minh | `domain=<domain>` |
| `organization.domain_missed` | lần đầu không tìm thấy bản ghi của một miền đã xác minh | `domain=<domain>` |
| `organization.domain_lapsed` | một miền hết hiệu lực và không còn tự động nhận thành viên | `domain=<domain>` |
| `organization.domain_recovered` | kiểm tra lại tìm thấy lại bản ghi bị thiếu, hoặc việc xác minh gỡ trạng thái hết hiệu lực | `domain=<domain>` |
| `organization.domain_removed` | một miền được giải phóng | `domain=<domain>` |
| `organization.sign_in_rules_set` | một quy tắc đăng nhập được đặt | `methods=<ids> tenantPins=<n> hostedDomainPins=<n>` |
| `organization.sign_in_rules_cleared` | một quy tắc đăng nhập bị xóa | slug |
| `organization.backfill` | một backfill không phải chạy thử | `organizationsCreated=<n> membershipsCreated=<n>` |
| `organization.scim_settings_set` | cài đặt SCIM được đặt | `externalTenants=<issuer/tenant,...> roleMap=<n> defaultRole=<role> groupRoles=<n>` |
| `organization.scim_settings_cleared` | cài đặt SCIM bị xóa | slug |
| `scim.organization_member_added` | một thư mục SCIM thêm một thành viên | `<userId>` |
| `scim.organization_member_linked` | một thư mục SCIM liên kết một thành viên | `<userId>` |
| `user.invited` | ai đó được mời | địa chỉ với phần local bị che (`***@acme.com`) |
| `user.invite_resent` | lời mời được gửi lại | như trên |

Các dòng ở trên đi qua `AuditEntry` (`Authagonal.Core.Services`), vốn mang tổ chức mà một dòng nói đến như một trường riêng: `OrganizationId`. Xem [Dòng audit theo tổ chức](#audit-rows-by-organization). Các dòng `scim.` có thông tin xác thực SCIM là tác nhân, và [SCIM theo phạm vi tổ chức](scim#audit-and-events) ghi thêm nhiều dòng như vậy.

### Dòng audit theo tổ chức {#audit-rows-by-organization}

`IAuditLogger` có một default interface member, `LogAsync(AuditEntry entry, CancellationToken ct = default)`, chuyển tiếp nguyên trạng tới `LogAsync(actor, action, entityType, entityId, detail, ct)` sáu tham số. `AuditEntry` là `{ Actor, Action, EntityType, EntityId, Detail, OrganizationId }`. Mọi dòng thư viện ghi về một tổ chức đều đi qua member mới này với `OrganizationId` được đặt: các action `organization.*` ở trên (gồm `organization.member.invited` của lời mời và `organization.member.joined` của bước kích hoạt), dòng `scim.organization_member_added` và các dòng khác của [SCIM theo phạm vi tổ chức](scim#audit-and-events), và các dòng của kết nối SSO và token SCIM (`saml_connection.created`, `saml_connection.updated`, `saml_connection.deleted`, `oidc_connection.created`, `oidc_connection.updated`, `oidc_connection.deleted`, `scim_token.created` và `scim_token.revoked`) của một kết nối hoặc token gắn với tổ chức, trong đó `OrganizationId` là null khi chúng không gắn. Hai dòng không mang tổ chức nào: `organization.backfill`, vốn trải qua nhiều tổ chức, cùng `user.invited`, vốn nói về người dùng (dòng riêng của tổ chức được ghi trong cùng lời gọi). `user.invite_resent` mang id của tổ chức mà lời mời đang chờ thuộc về, và không mang id nào khi không có một tổ chức duy nhất đang chờ.

Một logger ghi đè member này có thể lưu và đọc các dòng theo tổ chức; logger chỉ triển khai phương thức sáu tham số nhận mọi dòng đúng như trước, nên một host không đổi gì sẽ không thấy gì thay đổi. Thư viện không tự lưu dòng audit nào, vì vậy việc đọc chúng theo tổ chức là việc của logger của host. Với những gì chính thư viện lưu, xem [Đọc các sự kiện của một tổ chức](#reading-an-organizations-events).

## Sự kiện tổ chức {#organization-events}

Một host cần giữ thứ gì đó của riêng mình đồng bộ với các tổ chức (số ghế, thanh toán, bộ nhớ đệm về ai được làm gì) có thể nhờ thư viện báo cho mình mọi thay đổi. Mỗi thay đổi đối với một tổ chức, một tư cách thành viên của nó hoặc một miền của nó đều được ghi vào store riêng của host rồi chuyển cho một sink mà host đăng ký, bất kể điều gì gây ra thay đổi: Admin API, lời mời và bước kích hoạt, tư cách thành viên tự động, đăng nhập theo phạm vi tổ chức, SCIM, việc dọn một tài khoản đã xóa, hay một lời gọi của host tới `OrganizationOperations` hoặc các store. Một lần kiểm tra lại chỉ ghi nhận thời điểm miền được tìm thấy hoặc bị thiếu gần nhất thì không phát sự kiện nào; việc hết hiệu lực, và việc gỡ bỏ nó, là `organization.updated`.

**Sự kiện tắt cho đến khi host bật chúng.** Không có lời gọi dưới đây thì không có gì được ghi, bọc (decorate) hay phát đi, không bảng nào được tạo, và các tổ chức hoạt động như mọi khi.

### Bật sự kiện {#turning-events-on}

Triển khai `IOrganizationEventSink` (`Authagonal.Core.Services`) và đăng ký nó bằng `AddAuthagonalOrganizationEvents<TSink>`:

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

**Thứ tự gọi rất quan trọng.** Hãy gọi nó sau `AddAuthagonal` (hoặc `AddAuthagonalCore`) và sau phần đăng ký storage provider. Nó bọc `IOrganizationStore` và `IOrganizationMembershipStore` đang được đăng ký vào thời điểm đó (đăng ký cuối cùng của mỗi loại, bất kể vòng đời), nên một store đăng ký sau lời gọi sẽ không được bắt. Nếu thiếu một trong hai store, nó ném `InvalidOperationException` nêu rõ thứ tự này, và nó cũng ném nếu bị gọi hai lần. Nó đăng ký sink theo scoped (một scope mới cho mỗi lượt phát), `OrganizationEventOptions` đã cấu hình dưới dạng singleton (sự hiện diện của nó là cách route sự kiện và các thành phần khác biết sự kiện đang bật), bộ phát (dispatcher) dưới dạng hosted service, và một `IOrganizationEventStore` trong bộ nhớ chỉ khi storage provider chưa đăng ký cái nào; store trong bộ nhớ mất sự kiện cùng tiến trình, nên hãy dùng provider có lưu giữ chúng (xem [Sự kiện được lưu ở đâu](#where-events-are-stored)).

**Các store tổ chức của bạn phải hoạt động được ngoài một request.** Sự kiện dành cho host có store tổ chức phân giải ra cùng dữ liệu khi ở ngoài request. Dispatcher phân giải chúng trong một scope chạy nền không có request, nên các store chọn tenant theo request hiện tại sẽ khiến các mục được phân giải nhầm tenant, hoặc không có tenant nào.

`OrganizationEventOptions` có năm thiết lập, đều là `TimeSpan` và đều phải dương, với `RetryMaxDelay` không được ngắn hơn `RetryInitialDelay`:

| Thiết lập | Mặc định | Ý nghĩa |
|---|---|---|
| `PendingTimeout` | 30 giây | Một lần ghi đã được thông báo nhưng chưa bao giờ được chốt phải cũ đến mức nào thì dispatcher giải quyết nó từ trạng thái hiện tại của store |
| `PollInterval` | 2 giây | Tần suất dispatcher tìm việc |
| `RetryInitialDelay` | 1 giây | Thời gian chờ trước khi một sự kiện mà sink đã ném ngoại lệ được đưa lại; mỗi lần thất bại tiếp theo của cùng sự kiện nhân đôi thời gian này |
| `RetryMaxDelay` | 5 phút | Thời gian chờ dài nhất giữa các lần thử với một sự kiện |
| `Retention` | 30 ngày | Thời gian một sự kiện đã chuyển được giữ, tính từ `OccurredAt` của nó, trước khi bị dọn; tối thiểu 1 giờ |

`PollInterval` tối đa là 1 ngày và bốn thiết lập còn lại tối đa là 36500 ngày; phần đăng ký từ chối giá trị dài hơn, và `Retention` dưới 1 giờ.

### Sự kiện {#the-event}

`OrganizationEvent` (`Authagonal.Core.Models`) mang:

| Thuộc tính | Ý nghĩa |
|---|---|
| `Id` | Duy nhất, và giữ nguyên ở mọi lần chuyển lại cùng một sự kiện |
| `Type` | Một trong mười loại bên dưới (các hằng của `OrganizationEventTypes`) |
| `OrganizationId` | Tổ chức mà thay đổi thuộc về. Luôn được đặt |
| `Version` | Phiên bản của chủ thể sau thay đổi: tăng chặt theo từng chủ thể, cho phép có khoảng trống. [Khôi phục](backup-restore) sẽ đưa nó lùi lại |
| `OccurredAt` | Thời điểm trạng thái mà sự kiện mang được đọc lại từ store sau lần ghi |
| `Organization` | Các trường của tổ chức, trên sự kiện `organization.*` và `organization.domain.*` |
| `Membership` | `UserId`, `Status`, `Roles` và `GroupRoles`, trên sự kiện `organization.member.*`. `EffectiveRoles()` cho ra các vai trò được tính |
| `Domain` | `Domain` và `VerifiedAt`, trên sự kiện `organization.domain.*` |

**Chủ thể** là một tổ chức (theo id của nó) hoặc một tư cách thành viên (theo id tổ chức và id người dùng). Phiên bản được đếm theo từng chủ thể: các sự kiện của tổ chức dùng chung một bộ đếm, và mỗi thành viên có một bộ đếm riêng.

| `Type` | Kích hoạt khi | Mang |
|---|---|---|
| `organization.created` | một tổ chức được tạo | `Organization` sau thay đổi |
| `organization.updated` | một trường của tổ chức thay đổi, một miền được thêm, hoặc các trường của một miền thay đổi (kể cả `VerifiedAt` bị hủy xác minh hoặc đóng dấu lại) | `Organization` sau thay đổi |
| `organization.deleted` | một tổ chức bị xóa | `Organization` như trước đó |
| `organization.member.invited` | một tư cách thành viên trở thành `invited` (từ chưa có, `active` hoặc `suspended`) | `Membership` sau thay đổi |
| `organization.member.joined` | một tư cách thành viên trở thành `active` (từ chưa có, `invited` hoặc `suspended`) | `Membership` sau thay đổi |
| `organization.member.suspended` | một tư cách thành viên trở thành `suspended` | `Membership` sau thay đổi |
| `organization.member.removed` | một tư cách thành viên bị xóa, hoặc một thư mục đánh dấu nó là `removed` | `Membership` như trước khi bị gỡ |
| `organization.member.roles_changed` | tập vai trò được tính (`EffectiveRoles()`) thay đổi còn trạng thái thì không | `Membership` sau thay đổi |
| `organization.domain.verified` | `VerifiedAt` của một miền đổi từ null sang có giá trị, hoặc một miền được thêm vào đã được xác minh (`organization.updated` cũng được kích hoạt) | `Organization` sau thay đổi, và `Domain` như đã xác minh |
| `organization.domain.removed` | một miền bị gỡ khỏi tổ chức | `Organization` sau thay đổi, và `Domain` như trước đó (không có trạng thái sau) |

Đây là các loại sự kiện. Chúng không phải các action audit: `organization.domain_verified` là dòng audit do việc xác minh miền ghi, còn `organization.domain.verified` là sự kiện.

Một thay đổi kích hoạt loại nào được quyết định từ trạng thái trước và sau một lần ghi vào store. Thay đổi trạng thái mà đồng thời đổi vai trò chỉ kích hoạt sự kiện trạng thái, mang các vai trò mới. Một lần ghi không thay đổi gì thì không kích hoạt gì. Ngoại lệ: khi một instance khác ghi vào cùng tổ chức hoặc tư cách thành viên trong lúc một lần ghi đang diễn ra, lần ghi đó kích hoạt một sự kiện mang trạng thái đã lưu dù bản thân nó không thay đổi gì, để sự kiện của instance kia không phải là tiếng nói cuối cùng. Một lần ghi vào tổ chức có thể kích hoạt `organization.updated` cùng với các sự kiện miền; một lần ghi mà thay đổi duy nhất là xác minh hoặc gỡ miền (và `UpdatedAt`) chỉ kích hoạt các sự kiện miền đó; một lần ghi chỉ đổi `UpdatedAt` thì không kích hoạt gì. Các miền được ghép theo tên, còn `CreatedAt` và `UpdatedAt` là dữ liệu sổ sách mà phép so sánh bỏ qua.

### Bảo đảm chuyển phát {#delivery-guarantees}

- **Ghi trước khi chuyển.** Sự kiện được ghi vào event store trước khi sink biết đến nó, và chỉ được chuyển đi khi chính thay đổi đã được lưu. Một lần ghi thất bại, hoặc tiến trình chết giữa chừng, không tạo ra sự kiện nào trừ khi trạng thái được lưu thực sự đã đổi: sau `PendingTimeout`, dispatcher so sánh trạng thái hiện tại của tổ chức hoặc tư cách thành viên với trạng thái trước lần ghi và ghi một sự kiện nếu chúng khác nhau.
- **Ít nhất một lần.** Một sự kiện chỉ được đánh dấu đã chuyển sau khi `DeliverAsync` trả về. Sink ném ngoại lệ sẽ nhận lại cùng sự kiện đó sau một khoảng chờ (`RetryInitialDelay`, nhân đôi đến `RetryMaxDelay`), và các sự kiện sau chờ phía sau nó. Không sự kiện nào bị bỏ qua, nên không sự kiện nào bị mất; store giữ một sự kiện đã chuyển trong `Retention`.
- **Theo thứ tự chốt.** Các sự kiện được chuyển từng cái một theo thứ tự chúng được chốt vào store, bởi một dispatcher duy nhất. Khi đã cấu hình clustering, chỉ leader phát. Không có clustering thì mỗi instance đều phát, điều này có thể chuyển một sự kiện hai lần nhưng không bao giờ làm mất sự kiện nào.
- **Có thể được chuyển hai lần.** Một sự cố sau khi sink đã nhận sự kiện và trước khi nó được đánh dấu đã chuyển, một lần failover, hoặc một instance thứ hai sẽ chuyển lại nó, với cùng `Id`.

Các lần ghi của những bên ghi đồng thời lên một chủ thể nhận được phiên bản tăng dần, và phiên bản cao nhất mang trạng thái được lưu mới nhất, bất kể sự kiện nào đến phía consumer trước.

### Áp dụng sự kiện ở consumer {#applying-events-in-a-consumer}

Hãy coi `DeliverAsync` là idempotent. Bỏ qua một sự kiện có `Id` bạn đã áp dụng, và với mỗi chủ thể giữ trạng thái của `Version` cao nhất đã áp dụng; một sự kiện có phiên bản thấp hơn hoặc bằng cho cùng chủ thể là trạng thái cũ hơn và không thay đổi gì. Nhờ vậy consumer luôn ở trạng thái mới nhất dù sự kiện đến hai lần hay không đúng thứ tự. Phiên bản có thể nhảy số và chỉ tăng cho đến khi một bản sao lưu được khôi phục, nên đừng bao giờ chờ một phiên bản còn thiếu.

**Khôi phục sẽ đưa phiên bản lùi lại.** Khôi phục một bản sao lưu sẽ đưa các phiên bản, cùng với phần dữ liệu còn lại, về đúng như lúc sao lưu, nên các thay đổi sau đó được đánh số từ đấy và có thể bằng hoặc thấp hơn phiên bản cao nhất bạn đang giữ. Sau khi khôi phục, hãy bỏ các mốc phiên bản đã áp dụng và đọc lại trạng thái hiện tại của các tổ chức và thành viên trước khi áp dụng thêm sự kiện.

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

`TryAdvanceAsync` ở đây là của riêng host: một thao tác compare-and-set nguyên tử trên phiên bản cao nhất đã áp dụng của chủ thể. Một lần gỡ hoặc xóa mang trạng thái như trước đó; hãy áp dụng nó như một lần xóa và ghi nhớ phiên bản của nó, để một sự kiện cũ hơn của chủ thể đến sau không làm nó sống lại.

### Sự kiện được lưu ở đâu {#where-events-are-stored}

Mỗi provider giữ sự kiện trong store riêng của mình, triển khai `IOrganizationEventStore` (`Authagonal.Core.Stores`): Azure Table Storage trong `Authagonal.AzureProvider`, DynamoDB trong `Authagonal.AwsProvider`, và Postgres cùng SQLite trong `Authagonal.SqlProvider`. Store giữ các mục đang chờ, một bộ đếm phiên bản cho mỗi chủ thể, các sự kiện đã chốt cùng dấu đã chuyển và một chuỗi số thứ tự chốt dùng chung cho toàn store. Bộ đếm phiên bản được tăng bằng một lần ghi nguyên tử duy nhất (cập nhật kiểm tra ETag trên Azure, `UpdateItem` với `ADD` trên DynamoDB, một câu lệnh `UPDATE` duy nhất trên SQL), và việc chốt một sự kiện là idempotent theo `Id` của nó.

**Các bảng của nó chỉ được tạo khi sự kiện được bật.** Mỗi provider đăng ký event store cạnh các store tổ chức của mình, nhưng chỉ tạo các bảng của store ở lần dùng đầu tiên, mà chỉ các decorator và dispatcher mới gây ra. Một host không bao giờ gọi `AddAuthagonalOrganizationEvents` sẽ không có bảng mới, không có decorator và không có hosted service. Một host có store riêng thì triển khai interface và đăng ký nó dưới dạng singleton trước lời gọi.

### Đọc các sự kiện của một tổ chức {#reading-an-organizations-events}

`GET /api/v1/organizations/{id}/events?cursor={cursor}&limit={limit}` trả về các sự kiện đã ghi của một tổ chức, mới nhất trước (ngược với thứ tự chúng được chốt, không bao giờ sắp theo `OccurredAt` hay `Version`), dưới dạng `{ "items": [...], "nextCursor": "..." }`, phân trang như [Liệt kê thành viên](admin-api#list-members) và sau cùng cơ chế ủy quyền admin. Nó trả `404` khi sự kiện chưa được bật. Xem [Admin API](admin-api#list-organization-events). Mã `404` khi sự kiện chưa được bật mang lỗi `organization_events_not_enabled`. Sự kiện của một tổ chức đã bị xóa vẫn đọc được, mới nhất trước, cho đến khi chúng bị dọn; `organization_not_found` chỉ được trả về cho một id không có tổ chức, không có cursor và không có sự kiện.

## Vai trò theo phạm vi tổ chức {#organization-scoped-roles}

`OrganizationMembership.Roles` chứa các vai trò mà người dùng có **bên trong** tổ chức đó. Tên vai trò lấy từ danh mục vai trò hiện có của tenant: một ISV khai báo "Auditor" một lần, và mọi khách hàng cấp vai trò đó cho người của chính họ.

```csharp
membership.Roles = ["Auditor", "Site Manager"];
```

`OrganizationMembership.GroupRoles` giữ các vai trò mà [nhóm SCIM](scim#groups) của tổ chức mang lại. Nó được giữ riêng, để việc lưu `Roles` không bao giờ biến vai trò của một nhóm thành vĩnh viễn. `EffectiveRoles()` là cả hai gộp lại, và là thứ được tính ở mọi chỗ mục này nói đến vai trò.

Chúng được hợp vào claim `roles` cùng với các vai trò được gán trực tiếp cho người dùng và các vai trò được cấp qua tư cách thành viên nhóm SCIM, dưới cùng phép kiểm tra scope `roles`. Resource server không cần biết một vai trò được cấp trên toàn tenant hay theo từng tổ chức, nhưng **phải** đọc `org_id` cùng với `roles`, vì cùng một tên vai trò giờ mang nghĩa "trong tổ chức này".

Bốn quy tắc giới hạn cơ chế này:

- **Chỉ một tổ chức được chọn tường minh mới đóng góp vai trò**: tổ chức được nêu qua tham số `organization` hoặc qua một giới hạn client chỉ có một mục. Một tổ chức được thừa hưởng từ `AuthUser.OrganizationId` không đóng góp vai trò nào, cùng một sự bất đối xứng như ở phép kiểm tra tư cách thành viên.
- **Chỉ tư cách thành viên `active` mới đóng góp.** Một thành viên được mời nhưng chưa chấp nhận, hoặc đã bị tạm ngưng, không cấp gì cả, đúng như việc họ không cho phép điều gì.
- **Vai trò không bao giờ vượt qua ranh giới tổ chức.** Chúng được đọc từ bản ghi thành viên có khóa là tổ chức đã chọn, nên một vai trò nắm giữ ở tổ chức này không thể lọt vào token được phát hành cho tổ chức khác.
- **Các tiền tố dành riêng bị loại bỏ.** Một vai trò bắt đầu bằng `tenant:` hoặc `platform:` bị loại khi hợp và được ghi log ở mức Warning. Bản ghi thành viên là dữ liệu thuộc phạm vi khách hàng, nên nếu một tư cách thành viên có thể cấp `tenant:admin` thì "có thể quản lý tổ chức của mình" sẽ biến thành "có thể quản trị tenant". Vai trò được gán trực tiếp và các ánh xạ nhóm→vai trò của SCIM trên toàn tenant, vốn không bao giờ đọc các nhóm của một tổ chức, không bị ảnh hưởng: chúng được người vận hành ghi qua một bề mặt quản trị đã xác thực, và đó là thẩm quyền mà một bản ghi thành viên không có.

Vai trò được đọc lại từ bản ghi thành viên ở mỗi lần xoay vòng refresh, nên việc thay đổi chúng sẽ đến được một phiên đang hoạt động ở lần refresh tiếp theo.

Vai trò toàn tenant được **hợp với** vai trò của tổ chức chứ không bị thay thế: `tenant:admin` là thẩm quyền portal và vẫn còn sau khi chọn một tổ chức.

### Member, Administrator và AccountOwner {#member-administrator-and-accountowner}

Một ứng dụng có tổ chức gồm các thành viên thông thường, quản trị viên và một chủ sở hữu lưu các vai trò đó tại đây mà không cần mô hình vai trò riêng: các tên vai trò `Member`, `Administrator` và `AccountOwner` được ghi vào `OrganizationMembership.Roles` như mọi vai trò theo phạm vi tổ chức khác, và đi vào claim `roles` của một thành viên đăng nhập cho tổ chức đó theo bốn quy tắc nêu trên.

```csharp
membership.Roles = ["AccountOwner"];
```

Thư viện không gán ý nghĩa riêng nào cho ba tên này: nó không kiểm tra chúng, không xếp hạng chúng và không để vai trò này kéo theo vai trò kia, nên một thành viên cần giữ cả `Administrator` và `AccountOwner` thì có cả hai trong danh sách. Mỗi vai trò cho phép điều gì là quyết định của resource server. Việc thay đổi vai trò của một thành viên qua [Admin API](admin-api#update-member) (hoặc bất kỳ nơi ghi nào khác) sẽ kích hoạt `organization.member.roles_changed` khi [sự kiện](#organization-events) được bật.

### Scope giới hạn theo vai trò tại authorize {#role-gated-scopes-at-authorize}

Một scope có `Scope.AllowedRoles` chỉ được cấp cho người dùng giữ một trong các vai trò đó. Tại `/connect/authorize`, phép kiểm tra được áp dụng với các vai trò mà token của code sẽ mang trong `roles`: vai trò riêng của tài khoản và, chỉ khi có một tổ chức **được chọn tường minh** (tham số `organization`, một kết nối SSO theo phạm vi tổ chức, hoặc một client bị giới hạn đúng một tổ chức; xem [Thứ tự ưu tiên](#precedence)), vai trò mà một ánh xạ nhóm SCIM cấp cộng với vai trò của tư cách thành viên `active` trong tổ chức đó. Khi không chọn tổ chức nào, phép kiểm tra chỉ thấy vai trò riêng của tài khoản. Vì vậy, một scope được giới hạn cho `Administrator` hoặc `AccountOwner` được cấp tại authorize cho thành viên giữ vai trò đó trong tổ chức đã chọn, như tại refresh vốn đã vậy. Bốn quy tắc như trên được áp dụng: tổ chức thừa hưởng từ `AuthUser.OrganizationId` không đóng góp vai trò nào, thành viên đang được mời hoặc bị tạm ngưng không đóng góp vai trò nào, tổ chức bị vô hiệu hóa hoặc tổ chức mà client không được dùng không đóng góp vai trò nào, và vai trò có tiền tố dành riêng sẽ bị loại bỏ. Quy tắc thứ hai có một ngoại lệ: một tư cách thành viên bị thiếu hoặc `invited` của người dùng mà [tư cách thành viên tự động](#verified-domains-and-automatic-membership) sẽ cho tham gia khi phân giải chủ thể sẽ tính các vai trò mà dòng đã tham gia sẽ mang (không có nếu thiếu dòng, các vai trò được mời nếu đang được mời), tính trong bộ nhớ và không bao giờ ghi, nên kiểm tra và token không thể lệch nhau.

Việc tra cứu chỉ đọc. Nó chỉ chạy khi các vai trò riêng của tài khoản đã khiến mất một scope được yêu cầu, nên một host mà các scope không nêu vai trò tổ chức nào sẽ không đọc thêm gì và không thấy khác biệt. Nó không bao giờ ghi, từ chối hay ném ngoại lệ: tư cách thành viên tự động và mọi lần từ chối vẫn ở nơi chúng vốn có, tức bước phân giải chủ thể. Một scope mà người dùng vẫn chưa đủ điều kiện sẽ bị loại bỏ, hoặc yêu cầu bị từ chối với `access_denied` nếu không còn scope được yêu cầu nào. [Device flow](#device-flow) không có tham số `organization` hay kết nối SSO, nhưng một client thiết bị bị giới hạn đúng một tổ chức sẽ chọn tổ chức đó (xem [Thứ tự ưu tiên](#precedence)); vì vậy ở cả hai phép kiểm tra của thiết bị (màn hình phê duyệt và chính việc phê duyệt), vai trò của người phê duyệt được cộng thêm, như tại authorize, vai trò mà một ánh xạ nhóm SCIM cấp và vai trò của tư cách thành viên `active` trong tổ chức đó. Client thiết bị không bị giới hạn, hoặc giới hạn nhiều tổ chức, không chọn tổ chức nào và các phép kiểm tra của nó chỉ thấy vai trò riêng của tài khoản.

## Chọn tổ chức trên một authorization request {#selecting-an-organization-on-an-authorization-request}

Gửi `organization` kèm slug hoặc id của tổ chức:

```http
GET /connect/authorize
  ?client_id=mobiom-web
  &response_type=code
  &redirect_uri=https://audit.example.com/callback
  &scope=openid%20profile
  &organization=international-sos
  &code_challenge=...&code_challenge_method=S256
```

Giá trị phải khớp `^[A-Za-z0-9._~-]{1,200}$` (tập ký tự unreserved của RFC 3986); mọi giá trị khác là `invalid_request`. Cách nó được phân giải phụ thuộc vào chữ hoa chữ thường:

- **Có bất kỳ ký tự chữ hoa nào → chỉ được phân giải như một id, khớp chính xác.** Slug chỉ gồm chữ thường, nên giá trị như vậy không thể là slug. Chuyển nó thành chữ thường rồi vẫn hỏi chỉ mục slug sẽ là hỏi "có slug của tổ chức nào là dạng chữ thường của id này không?", và nếu có, bên gọi đang nêu một id sẽ được trao cho một khách hàng khác.
- **Toàn chữ thường → slug trước, rồi tới id.** Nó có thể là một trong hai, và slug là thứ relying party thường gửi. Không mơ hồ vì store không cho phép một id và một slug có chung giá trị.

`org_slug` và `org_id` được chấp nhận làm bí danh: cả hai đều đang được dùng ở các nhà cung cấp khác, và lặng lẽ bỏ qua cái mà máy chủ này không chọn còn tệ hơn chấp nhận cả hai. Gửi hai tham số trỏ tới các tổ chức *khác nhau* sẽ bị từ chối với `invalid_request`: request mang hai nghĩa, và dù máy chủ chọn cái nào, relying party cũng đã được báo là cái kia. Lặp lại bất kỳ tham số nào trong ba tham số này cũng bị từ chối vì cùng lý do như với `redirect_uri`.

Tham số này được giữ nguyên qua vòng đi về giao diện đăng nhập, vì toàn bộ URL authorize được truyền dưới dạng `returnUrl`. Nó cũng hoạt động qua [Pushed Authorization Requests](par) mà không cần làm thêm gì: endpoint PAR lưu mọi trường được gửi tới, và `/connect/authorize` đọc payload đã đẩy thay vì query.

### Thứ tự ưu tiên {#precedence}

Tổ chức được phân giải theo thứ tự sau:

1. **Khi refresh, tổ chức mà grant được phát hành cho.**
2. **Tổ chức mà một [kết nối SSO theo phạm vi tổ chức](self-service-sso#organisation-scoped-connections) đã xác thực phiên này cho.** Nguồn duy nhất ở đây đã được *chứng minh* thay vì do bên gọi khẳng định: người dùng đã đăng nhập tại một IdP thuộc về đúng một tổ chức. Một request nêu tổ chức khác sẽ bị từ chối với `access_denied` thay vì lặng lẽ được phát hành cho tổ chức kia.
3. **Tham số `organization`.**
4. **`OAuthClient.RestrictedToOrganizationIds`, khi nó chứa đúng một mục.** Một ứng dụng dành riêng cho từng khách hàng nêu tổ chức của mình một lần, lúc đăng ký, và relying party của nó không bao giờ gửi tham số nào. Đây là dạng mà hầu hết các sản phẩm một-instance-mỗi-khách-hàng mong muốn.
5. **`AuthUser.OrganizationId`**: tổ chức được lưu trên chính tài khoản.

Các quy tắc 1-4 là các lựa chọn *tường minh* và phải thỏa mãn điều kiện thành viên. Quy tắc 5 không đòi hỏi tư cách thành viên: bản thân bản ghi tài khoản đã là lời khẳng định thuộc về tổ chức, và đòi hỏi thêm một lời khẳng định thứ hai sẽ khóa ngoài mọi người dùng đã có từ trước ngay khi tổ chức tương ứng được tạo. Tư cách thành viên `suspended` hoặc `removed` được ưu tiên hơn bản ghi; `invited` thì không, nên một `OrganizationId` trên tài khoản mà chưa lần gỡ nào xóa vẫn có hiệu lực với người đồng thời đang được mời. Thành viên `suspended` hoặc `removed` không thừa hưởng gì từ `AuthUser.OrganizationId` (token không mang `org_id`), và việc gỡ bỏ một tư cách thành viên, qua admin API hoặc `OrganizationOperations`, cũng xóa `OrganizationId` của tài khoản khi nó chỉ tới tổ chức đó, vì một hàng đã xóa không thể phân biệt được với một hàng chưa từng tồn tại. Một host xóa trực tiếp các hàng thành viên qua `IOrganizationMembershipStore` phải tự xóa trường này.

Khi gỡ một thành viên, tài khoản ghi lại những gì việc gỡ đã lấy đi. `OrganizationId` được khôi phục khi tư cách thành viên của người đó trở lại `active` (được thêm qua API thành viên hoặc thư mục của tổ chức, được kích hoạt tại đó, tham gia qua tên miền đã xác minh hoặc đăng nhập qua kết nối riêng của tổ chức, hoặc chấp nhận lời mời), trừ khi từ đó tài khoản đã được gán giá trị khác. Thêm lại họ dưới dạng `invited` hoặc `suspended` thì trường vẫn để trống và ghi chú được giữ cho đến lúc đó. Việc tạm ngưng chỉ tính cho tổ chức nơi nó được đặt: khi một giá trị cũ chỉ tới hai tổ chức, tư cách thành viên đang hoạt động ở một trong hai cho phép tài khoản vẫn mang giá trị đó, và việc gỡ người đó khỏi tổ chức kia vẫn giữ nguyên nó. Khi việc thêm và việc gỡ cùng một người diễn ra đồng thời, trường này đi theo tư cách thành viên còn lại: không còn tư cách nào thì tài khoản không giữ tổ chức. Một giá trị cũ từng chỉ tới hai tổ chức và đã bị lấy đi khi gỡ khỏi cả hai sẽ được khôi phục khi thêm người đó trở lại một trong hai.

Các ghi chú này là thuộc tính tùy chỉnh của tài khoản. Tài khoản giữ chúng cho 20 tổ chức mà người đó bị gỡ gần đây nhất. Với tổ chức cũ hơn, thêm lại không khôi phục gì và yêu cầu tạo từ thư mục của tổ chức đó nhận `409`. Điều tương tự xảy ra khi thuộc tính tùy chỉnh của tài khoản không còn chỗ cho ghi chú (hơn 32.500 ký tự ở dạng JSON như được lưu, ký tự ngoài ASCII được tính theo chuỗi thoát sáu ký tự mà chúng được ghi; hơn 24.000 trên Azure Table có bộ mã hóa trường): việc gỡ vẫn thực hiện mà không có ghi chú và một cảnh báo được ghi vào log, `OrganizationId` vẫn bị xóa trống, và thêm người đó lại không khôi phục giá trị này. Khi giá trị mà việc gỡ đã lấy đi không còn chỉ tới tổ chức đó, chẳng hạn một tổ chức được khớp với giá trị cũ theo tên hiển thị đã được đổi tên từ đó, tài khoản nhận id của tổ chức thay vào.

Một ứng dụng [cấp phát](provisioning) trả về một tổ chức tức là đang gán tổ chức đó. Tài khoản không có `OrganizationId` nhận giá trị mà ứng dụng trả về, và một ứng dụng chưa cấp phát người dùng vẫn được hỏi sau đó, ví dụ khi một client yêu cầu nó được ủy quyền lần đầu. Vì vậy một ứng dụng vẫn trả về tổ chức cho một thành viên đã bị gỡ sẽ gắn lại nhãn: hãy gỡ thành viên đó ở đó nữa.

Trước khi có ai xác thực (home-realm discovery, danh sách provider trên trang đăng nhập, `/sso-check`), chưa có người dùng và chưa có grant, nên chỉ các quy tắc 3, 4 và sau đó `ITenantContext.OrganizationId` được phân giải. Xem [Kết nối theo phạm vi tổ chức](self-service-sso#organisation-scoped-connections).

## Giới hạn một client vào một tổ chức {#restricting-a-client-to-an-organization}

```csharp
client.RestrictedToOrganizationIds = ["org_7f3a"];
```

Mỗi mục phải khớp dạng id tổ chức `^[A-Za-z0-9._~-]{1,200}$`; admin API trả `400 invalid_request` cho một mục rỗng hoặc sai định dạng, vì một giới hạn liệt kê id mà không tham số `organization` nào gửi được sẽ không khớp gì cả, và một giới hạn không khớp gì cả sẽ từ chối mọi request. Một danh sách `null` được chuẩn hóa thành rỗng.

Rỗng (điều mà mọi client hiện có đều đang có) nghĩa là không giới hạn. Một request có tổ chức không nằm trong danh sách sẽ bị từ chối với `access_denied`. Một danh sách một mục cũng đồng thời chọn tổ chức, theo quy tắc 4 ở trên. Một danh sách nhiều mục thì giới hạn nhưng không chọn: request vẫn phải nêu một tổ chức, nếu không sẽ bị từ chối với `account_selection_required`.

## Tổ chức trên trang đăng nhập {#organizations-on-the-login-page}

Trước khi có ai đăng nhập thì chưa có người dùng, nên trang đăng nhập phải tự biết từ chính request rằng nó dành cho tổ chức nào. `PreAuthOrganizationResolver` làm việc này cho trang đăng nhập theo thứ tự dưới đây; quy tắc đầu tiên chỉ ra một tổ chức sẽ thắng.

1. **Ghim host có thẩm quyền.** Host đã ghim tên miền của request vào một tổ chức và đánh dấu ghim đó là có thẩm quyền (xem [Ghim một host vào một tổ chức](#pinning-a-host-to-an-organization)). Một ghim không chỉ tới tổ chức nào tồn tại (đã bị xóa) thì không được tính là ghim: việc phân giải tiếp tục. Trang đăng nhập làm vậy một cách im lặng; chỉ việc thực thi trên `/connect/authorize` và `/connect/par` mới ghi log cảnh báo.
2. **`organization` chỉ trên `/accept-invite`.**
3. **Tổ chức của request ủy quyền**: `organization`, `org_slug` hoặc `org_id` trong query của `returnUrl`, hoặc bên trong request đã được đẩy (push) mà `request_uri` của nó chỉ tới; khi đó tham số và client của request ấy thay thế các giá trị bên ngoài.
4. **Mục duy nhất trong `RestrictedToOrganizationIds` của một client đang được bật.**
5. **Một ghim không có thẩm quyền**, xét sau cùng.

Mỗi tên được phân giải trước như slug, rồi như id, giống như trong [Chọn một tổ chức trong request ủy quyền](#selecting-an-organization-on-an-authorization-request). Việc phân giải này không kiểm tra tổ chức có đang được bật hay không, nên trang đăng nhập của một tổ chức đã bị vô hiệu hóa vẫn hiển thị thương hiệu của nó; endpoint ủy quyền vẫn từ chối tổ chức đó. Mọi lỗi đều cho kết quả là không có tổ chức, không bao giờ là một trang lỗi.

### Ghim một host vào một tổ chức {#pinning-a-host-to-an-organization}

Host đánh dấu tổ chức mà nó đã phân giải cho một request là có thẩm quyền bằng cách trả về `true` từ `ITenantContext.OrganizationIdIsAuthoritative`, một default interface member có giá trị mặc định `false`. Một ghim chỉ có thẩm quyền khi giá trị đó là `true` và `OrganizationId` không rỗng. Host không đặt cả hai thì hoạt động như trước: ghim xếp sau cùng, như quy tắc 5 ở trên.

Máy chủ độc lập không cần viết mã. Ánh xạ mỗi tên host tới **id** của tổ chức (không phải slug) trong `Organizations:PinnedHosts`:

```json
{
  "Organizations": {
    "PinnedHosts": {
      "login.acme.example": "org_7f3a"
    }
  }
}
```

hoặc, không dùng tệp:

```bash
# environment
Organizations__PinnedHosts__login.acme.example=org_7f3a

# command line
--Organizations:PinnedHosts:login.acme.example=org_7f3a
```

Host được so sánh không phân biệt hoa thường với tên host của request, và cổng bị bỏ qua. Một mục khớp sẽ đặt `OrganizationId` và biến nó thành có thẩm quyền; không có mục, hoặc không có section, thì không có gì thay đổi. Một id không chỉ tới tổ chức nào là ghim treo và được xử lý như ở trên.

### Ghim có thẩm quyền áp đặt điều gì {#what-an-authoritative-pin-enforces}

Dưới một ghim có thẩm quyền, `/connect/authorize` và `POST /connect/par` (và không endpoint nào khác) bị ràng buộc vào tổ chức đã ghim:

- Request không chỉ định tổ chức nào (`organization`, `org_slug` hoặc `org_id`) sẽ được thêm `organization=<id đã ghim>`: vào query, hoặc với PAR là vào form body. Với request ủy quyền mang `request_uri`, việc ghim được áp dụng cho các tham số của request đã lưu mà nó chỉ tới: nếu request đó không chỉ định tổ chức nào thì nó được tiếp tục với tổ chức đã ghim, còn nếu chỉ định tổ chức khác thì bị từ chối như bên dưới. Các tên tham số này được so khớp không phân biệt chữ hoa chữ thường.
- Request chỉ định tổ chức đã ghim, bằng slug hoặc id, được cho qua.
- Request chỉ định bất kỳ tổ chức nào khác, hoặc một tổ chức không tồn tại, bị từ chối và không bao giờ được chuyển hướng:

```http
HTTP/1.1 400 Bad Request
Cache-Control: no-store

{"error":"access_denied","error_description":"The requested organization is not available on this domain."}
```

- PAR chỉ được đọc khi body của nó là `application/x-www-form-urlencoded`; mọi body khác đều bị từ chối. Độ dài khai báo vượt quá 32 KiB được để cho endpoint xử lý, endpoint này trả 413; body không khai báo độ dài được đọc tối đa 32 KiB và bị từ chối nếu vượt quá. Body được khôi phục sau khi đọc.

Những từ chối mà các endpoint vốn đã đưa ra sau khi tổ chức được chọn (không là thành viên, hạn chế client, tổ chức bị vô hiệu hóa) không thay đổi.

### Thương hiệu tổ chức {#organization-branding}

`Organization.BrandingJson` được `OrganizationBranding.Merge(JsonObject tenantBranding, Organization organization, ILogger logger)` trộn theo từng trường đè lên thương hiệu nằm bên dưới. Trên trang đăng nhập, đó là thương hiệu của tenant, với [bộ thương hiệu](branding#branding-sets) của client đè lên trên khi trang có bộ đó. Hàm trả về một `JsonObject` mới và không thay đổi đầu vào. Các quy tắc:

- Khóa null hoặc không có sẽ kế thừa giá trị bên dưới.
- Khóa không xác định bị bỏ qua. Khóa được so khớp không phân biệt hoa thường.
- Giá trị sai kiểu JSON cho khóa của nó giữ giá trị bên dưới, chỉ cho khóa đó.
- `languages` thay thế danh sách bên dưới; nó không được trộn.
- `BrandingJson` sai định dạng, hoặc không phải một đối tượng JSON, không thay đổi gì.
- Tổ chức không thể đặt `showRegistration`; nó luôn giữ giá trị bên dưới.

Các khóa mà tổ chức có thể đặt là các tùy chọn thương hiệu của ứng dụng đăng nhập (xem [Thương hiệu](branding)) và năm màu email (`emailBg`, `emailHeaderColor`, `emailCardBg`, `emailFooterColor`, `emailLogoBg`).

### Boot payload của trang đăng nhập {#the-login-boot-payload}

`LoginBootPayloadBuilder` thực hiện một lần phân giải cho trang đăng nhập và trả về `{ branding, providers, organization }`: thương hiệu đã trộn (của tenant, rồi [bộ thương hiệu](branding#branding-sets) của client, rồi của tổ chức), danh sách nhà cung cấp của tổ chức đó, và `organization` dưới dạng `{ id, slug, name }` hoặc `null`. `MapAuthagonalLoginFallback()` phục vụ `index.html` của ứng dụng đăng nhập với payload đó được nhúng dưới dạng `<script type="application/json" id="authagonal-boot">` ngay trước `</head>`; máy chủ độc lập gọi hàm này. Xem [Thương hiệu](branding#organisation-name).

## Các claim {#the-claims}

Trên cả ID token lẫn access token:

| Claim | Giá trị | Scope |
|---|---|---|
| `org_id` | `Organization.Id` | không có; luôn có mặt khi chủ thể có tổ chức |
| `org_slug` | `Organization.Slug` | không có; luôn có mặt khi tổ chức là một bản ghi thật |
| `org_name` | `Organization.DisplayName` | `profile` |

**`org_id` và `org_slug` cố ý không bị giới hạn theo scope.** Chúng là ngữ cảnh ủy quyền, không phải dữ liệu hồ sơ: chúng cho biết token được phép hành động cho khách hàng nào, đó là điều đầu tiên mà một resource server phục vụ nhiều khách hàng kiểm tra, trước khi nó quyết định có quan tâm tới tên hay không, và thường trên một token không hề yêu cầu profile. Khi bị giới hạn bởi `profile`, một client chỉ dùng API yêu cầu riêng `openid` sẽ nhận được token không có tổ chức nào, điều này được hiểu là "không thuộc về ai": resource server hoặc từ chối một bên gọi hợp lệ, hoặc coi token là không có phạm vi và phục vụ dữ liệu của mọi khách hàng từ nó. Lỗi thứ hai diễn ra âm thầm, và đó mới là lỗi quan trọng.

Phát hành chúng không giới hạn không để lộ điều gì mà client chưa xác lập: nó đã chọn tổ chức, hoặc nó bị giới hạn vào một tổ chức. `org_name` giữ giới hạn `profile` vì đó là dữ liệu trình bày, và không có gì nên dựa vào nó để ủy quyền.

Một tài khoản không có tổ chức sẽ không phát ra claim nào trong ba claim này, nên một token trước đây không mang claim tổ chức nào thì giờ vẫn không mang.

Cả ba đều là claim dành riêng: không danh sách `UserClaims` của scope nào và không thuộc tính người dùng tùy chỉnh nào có thể tạo ra hay ghi đè chúng. Điều đó quan trọng nhất với `org_slug`, vốn là khóa ổn định mà relying party so sánh với instance khách hàng đang phục vụ. Một giá trị tự khẳng định sẽ chính là câu trả lời cho phép so sánh đó.

Một tài khoản mang id tổ chức không phân giải được tới bản ghi nào chỉ phát ra mỗi `org_id`. Việc thiếu `org_slug` nghĩa là "không có slug", không bao giờ là "bị giữ lại".

**Kiểm tra `org_id` trong ứng dụng của bạn:**

```csharp
var orgId = User.FindFirst("org_id")?.Value;
if (!string.Equals(orgId, ThisInstanceOrganizationId, StringComparison.Ordinal))
    return Results.Forbid();
```

## Userinfo, introspection và token exchange {#userinfo-introspection-and-token-exchange}

**`/connect/userinfo`** trả về `org_id`, `org_slug`, `org_name` và `roles` từ **token được xuất trình**, không phải từ bản ghi người dùng. `org_id` và `org_slug` được trả về bất cứ khi nào token mang chúng và tổ chức vẫn còn đúng với người đó (xem [Refresh](#refresh)), không bị giới hạn theo scope, vì cùng lý do chúng không bị giới hạn trên chính token; `org_name` cần `profile`. Đó là nguồn duy nhất có thể đúng khi một người dùng có thể thuộc nhiều tổ chức: tài khoản mang một giá trị mặc định, còn token nêu tổ chức mà grant thực sự được phát hành cho. Các trường hồ sơ (`email`, `name`, `phone_number`) vẫn lấy theo thời gian thực: đó là thông tin hiện tại của chủ thể, đúng là thứ userinfo dùng để cung cấp.

Vì vậy gắn nhãn lại một tài khoản không làm thay đổi những gì userinfo nói về một token đã được phát hành, và một người dùng đăng nhập vào tổ chức B không bao giờ được báo `org_id` A bởi chính máy chủ đã đặt B vào ID token của họ.

**`/connect/introspect`** bao gồm `org_id` và `org_slug` khi token mang chúng và tổ chức vẫn còn đúng với người đó. Một resource server tự kiểm tra JWT sẽ đọc chúng từ token; một resource server dùng introspection thay vào đó giờ cũng nhận được cùng câu trả lời.

**Token exchange RFC 8693** chuyển `org_id`, `org_slug` và `org_name` từ subject token sang token được trao đổi, và áp dụng `RestrictedToOrganizationIds` của client **thực hiện trao đổi** lên chúng: một client được đăng ký để phục vụ một khách hàng không thể trao đổi token của khách hàng khác, và không thể trao đổi một token không mang tổ chức nào. Vì `org_id` không bị giới hạn theo scope, phép kiểm tra đó cũng hoạt động với một token resource server được phát hành mà không có scope `profile`: theo cách giới hạn cũ, token như vậy trông như không thuộc về ai, và một client bị giới hạn bị từ chối chính lưu lượng của nó. Một lần từ chối là `invalid_target`, khớp với các lần từ chối theo chính sách target khác trên đường này. Một lần trao đổi là một phép chiếu của một phiên đã có, và một phép chiếu đánh rơi tổ chức mà nó đang hành động cho sẽ trở thành không xác định được thuộc về ai chứ không hẹp hơn. `ITokenExchangeSubjectTransformer` của host vẫn có thể cố ý gắn lần trao đổi sang một tổ chức khác (đó là mục đích của các lần trao đổi gắn ngữ cảnh), nhưng nó phải nói rõ điều đó.

Một tổ chức do transformer gắn, tức là tổ chức mà nó đặt lên subject và khác với tổ chức subject đang mang khi được trao cho transformer, là quyết định của host chứ không phụ thuộc vào việc tổ chức đó có đúng với người dùng hay không, và token được trao đổi ghi lại điều đó trong claim `org_bound_by_host`. `/connect/userinfo` và `/connect/introspect` báo tổ chức của một token như vậy đúng như token nêu, không qua phép kiểm tra tư cách thành viên mô tả ở trên: kể cả khi tổ chức yêu cầu tư cách thành viên mà người dùng không có, và khi id không có bản ghi tổ chức nào. **Việc chấm dứt một tổ chức đã được gắn là trách nhiệm của host**: không thao tác nào trên tư cách thành viên hay trên tổ chức gỡ được nó khỏi các câu trả lời về một token đã phát hành, token đó vẫn nêu tổ chức này cho đến khi hết hạn hoặc bị thu hồi. Không thuộc tính tùy chỉnh, claim của scope, thuộc tính của transformer hay client nào có thể đặt claim này lên một token hoặc gỡ nó ra, và cả hai endpoint đều không trả về nó. Claim không được đặt khi transformer để nguyên tổ chức. Transformer đặt slug và tên của tổ chức mà nó gắn: một `org_slug` hoặc `org_name` mà nó để nguyên như khi được trao sẽ không có trong token được trao đổi. Việc đó được xét theo giá trị, nên khi tổ chức được gắn có đúng cùng tên với tổ chức được trao, token không mang `org_name`. Vai trò và nhóm giữ nguyên như khi được trao, kể cả những vai trò và nhóm có trong tổ chức bị gắn đổi đi, nên transformer gắn một tổ chức khác phải tự đặt chúng. Trao đổi tiếp một token như vậy không mang claim này theo: tư cách thành viên được đọc lại, như với mọi subject token, nên tổ chức không đúng với người dùng sẽ bị bỏ ở đó, trừ khi transformer gắn lại.

Một lần trao đổi chỉ cho, về tổ chức, những gì một lần refresh subject token sẽ cho tại thời điểm đó, nên tư cách thành viên được đọc lại. Khi từ đó đến nay người dùng đã bị đình chỉ hoặc bị xóa khỏi tổ chức, tổ chức đã bị vô hiệu hóa hoặc xóa, hoặc tổ chức yêu cầu tư cách thành viên cho token mà người dùng không còn là thành viên, token mới không mang `org_id`, `org_slug` hay `org_name`, và client bị giới hạn theo tổ chức bị từ chối với `invalid_target`. Các vai trò và nhóm mà tài khoản không còn giữ sẽ bị bỏ, cũng như scope chỉ mở cho một vai trò mà tài khoản không còn giữ; yêu cầu nêu đích danh scope như vậy bị từ chối với `invalid_scope`. Phép kiểm tra này là `IOidcSubjectResolver.ResolveExchangeStandingAsync`: resolver dựa trên user store của thư viện đã triển khai nó, và host có resolver riêng cũng cần triển khai, nếu không các lần trao đổi của nó sẽ sao chép các claim này từ subject token mà không kiểm tra.

## Refresh {#refresh}

Tổ chức mà một grant được phát hành cho được mang qua mọi lần xoay vòng refresh, và được kiểm tra lại ở mỗi lần. Vì vậy ba điều sau có hiệu lực ở lần xoay vòng tiếp theo thay vì phải đợi hết thời gian sống của refresh:

- gỡ bỏ hoặc tạm ngưng một tư cách thành viên,
- tắt một tổ chức (`Enabled = false`),
- thu hẹp `RestrictedToOrganizationIds` của một client.

**Mỗi điều này từ chối lần refresh; không điều nào thu hồi grant.** Refresh token được xuất trình không bị tiêu thụ và họ token vẫn nguyên vẹn, nên chuỗi vẫn có thể bị từ chối chừng nào điều kiện còn đúng và tiếp tục ngay khi điều kiện không còn đúng nữa: khôi phục tư cách thành viên, hoặc bật lại một tổ chức, sẽ đưa phiên trở lại mà không cần đăng nhập lại. Grant vẫn hết hạn theo thời gian sống tuyệt đối của chính nó. Đây là cùng một dạng như với người dùng bị vô hiệu hóa, có các lần refresh bị từ chối chừng nào `IsActive` còn là false.

Điều đầu tiên trong ba điều trên có một ngoại lệ. Một tổ chức đã tắt [`RequireMembershipForTokens`](#turning-the-membership-gate-off) không từ chối gì vì tư cách thành viên: khi tổ chức đó được chọn tường minh, các token mới và các lần refresh vẫn nêu nó cho người đã bị tạm ngưng hoặc bị xóa từ đó đến nay, nhưng không kèm các vai trò của tư cách thành viên. `/connect/userinfo` và `/connect/introspect` bỏ tổ chức đó ra chừng nào còn một dòng `suspended` hoặc `removed` được ghi lại; sau một lần xóa đã xóa luôn dòng đó, chúng vẫn tiếp tục trả về tổ chức.

Để thực sự kết thúc một phiên, hãy thu hồi grant: `POST /connect/revocation` với refresh token, hoặc `GrantRevocation` ở phía host. Tắt một tổ chức là một cổng chặn, không phải một lần thu hồi.

Một grant chỉ thừa hưởng tổ chức của tài khoản thì được suy ra lại ở mỗi lần xoay vòng, nên việc gắn nhãn lại một tài khoản vẫn có hiệu lực. Việc tạm ngưng hoặc gỡ bỏ cũng vậy: lần refresh thành công và các token mới không mang `org_id`. Client bị giới hạn ở hai tổ chức trở lên là ngoại lệ: khi không còn tổ chức nào để suy ra thì không có gì để chọn giữa chúng, và lần refresh bị từ chối với `400 invalid_grant` chừng nào tình trạng đó còn kéo dài.

Việc tạm ngưng hoặc gỡ bỏ không thay đổi các access token đã cấp: một resource server tự kiểm tra token sẽ đọc `org_id` từ nó cho đến khi nó hết hạn. `/connect/userinfo` và `/connect/introspect` đọc lại tư cách thành viên, như token exchange làm, và bỏ `org_id`, `org_slug` và `org_name` khi tổ chức không còn đúng với người đó, trừ khi host đã [gắn nó trong một lần token exchange](#userinfo-introspection-and-token-exchange). Token vẫn hợp lệ cho người đó. Với một tài khoản đã bị xóa, userinfo từ chối token, còn introspection vẫn báo token đang hoạt động nhưng bỏ `org_id` và `org_slug` theo cùng điều kiện. Nếu host của bạn có `IOidcSubjectResolver` riêng, hãy hiện thực `ResolveExchangeStandingAsync` trên đó. Không có phương thức này, userinfo và introspection báo tổ chức được nêu trong token, ngay cả sau khi người đó đã bị tạm ngưng trong tổ chức hoặc bị gỡ khỏi tổ chức.

**Chuyển tổ chức là một authorization request mới**, không phải một lần refresh. Gửi lại `/connect/authorize` với một `organization` khác; phiên hiện có được dùng lại, nên không cần đăng nhập lần thứ hai, và một grant mới bắt đầu. Đừng mong endpoint refresh thay đổi tổ chức: nó không có user agent và không có bước chấp thuận, và grant ghi lại các scope đã được chấp thuận cho tổ chức mà nó được phát hành cho.

## Tắt phép kiểm tra tư cách thành viên {#turning-the-membership-gate-off}

```csharp
organization.RequireMembershipForTokens = false;
```

Mặc định bật. Hãy tắt nó cho một bản triển khai dùng tổ chức cho thương hiệu và định tuyến thay vì cho quyền truy cập: khi đó bất kỳ ai nêu được tên tổ chức đều được phát hành token cho tổ chức đó. Một tổ chức mà tư cách thành viên chỉ mang tính tham khảo thì không phải là một ranh giới; hãy đưa ra lựa chọn này một cách có cân nhắc.

## Từ chối phát hành từ một hook của host {#refusing-an-issuance-from-a-host-hook}

`IAuthHook.OnTokenIssuingAsync` được gọi ngay trước khi các grant `authorization_code`, `refresh_token` và `device_code` phát hành bất cứ thứ gì, kèm chủ thể đã phân giải:

```csharp
public Task OnTokenIssuingAsync(TokenIssuanceContext context, CancellationToken ct = default)
{
    if (IsOffboarded(context.SubjectId, context.ClientId))
        throw new InvalidOperationException("This account is being offboarded.");
    return Task.CompletedTask;
}
```

Ném ngoại lệ sẽ từ chối việc phát hành với `access_denied` và thông điệp của ngoại lệ làm `error_description`; ném một `ProtocolTokenException` thay vào đó cho phép nêu lỗi OAuth của riêng bạn. Trên đường refresh, phép kiểm tra chạy **trước** khi xoay vòng, nên một lần từ chối để refresh token được xuất trình không bị tiêu thụ và họ token vẫn nguyên vẹn: "chưa phải lúc này" không có nghĩa là "kết thúc phiên này".

Đây là một thành viên interface mặc định, nên một `IAuthHook` hiện có mà không ghi đè nó sẽ không bị ảnh hưởng. Hai lần phát hành cho agent (`client_credentials` và token exchange, mỗi cái kèm một agent profile) gọi nó đúng như trước đây.

## Các trường hợp từ chối {#refusals}

| Điều kiện | Lỗi |
|---|---|
| Hai bộ chọn nêu các tổ chức khác nhau | `invalid_request` |
| Bất kỳ bộ chọn nào bị lặp lại | `invalid_request` (trả trực tiếp, không phản chiếu về `redirect_uri`) |
| Tổ chức được nêu không tồn tại | `access_denied` |
| Tổ chức đang bị tắt | `access_denied` |
| Client không được phép cho tổ chức này | `access_denied` |
| Người dùng không phải thành viên đang hoạt động (lựa chọn tường minh) | `access_denied` |
| Client phục vụ nhiều tổ chức, request không nêu tổ chức nào | `account_selection_required` |

## Device flow {#device-flow}

Device grant không có authorization request để mang tham số, nên nó rơi xuống giới hạn client rồi tới giá trị mặc định của tài khoản. Một device client cần được ghim vào một tổ chức nên được đăng ký với `RestrictedToOrganizationIds` chỉ có một mục.

## Nâng cấp một bản triển khai hiện có {#upgrading-an-existing-deployment}

Không có gì thay đổi cho tới khi một tổ chức tồn tại. Khi chưa có bản ghi nào:

- không request nào có thể chọn một tổ chức,
- không có phép kiểm tra tư cách thành viên nào được kích hoạt,
- một tài khoản mang `OrganizationId` cũ vẫn tiếp tục phát ra `org_id` từ bản ghi người dùng, đúng như trước đây,
- token cho một người dùng không có tổ chức không mang claim nào trong ba claim,
- các scope giới hạn theo vai trò tại authorize chỉ được lọc theo vai trò riêng của tài khoản, như trước,
- không có sự kiện tổ chức nào được ghi hay chuyển đi, và không có bảng nào cho chúng, cho đến khi host gọi `AddAuthagonalOrganizationEvents`.

Một tư cách thành viên bị gỡ bởi phiên bản trước đó đã để nguyên `OrganizationId` của tài khoản, và tài khoản như vậy không thể phân biệt được với tài khoản chưa từng có tư cách thành viên. Để nó không còn mang tổ chức đó, hãy thêm lại tư cách thành viên dưới dạng `suspended`.

Khi bạn tạo tổ chức, hãy cấp tư cách thành viên **trước khi** trỏ một client hoặc một relying party tới tổ chức đó: một lựa chọn tường minh đòi hỏi tư cách thành viên đang hoạt động, và một khách hàng có người dùng mang bản ghi nhưng không có tư cách thành viên sẽ bị từ chối.

Quy tắc đăng nhập và miền đăng ký bị tắt cho đến khi được cấu hình. Khi chưa có chúng, mọi lần đăng nhập, đăng ký và đặt lại mật khẩu đều phản hồi như trước, claim `sign_in_method` của phiên không làm thay đổi token nào, và một tổ chức hoặc kết nối đã lưu từ trước được đọc là không có quy tắc và không có miền đăng ký.
