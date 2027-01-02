---
layout: default
title: Di chuyển dữ liệu
locale: vi
---

# Di chuyển từ Duende IdentityServer

Gói `Authagonal.Migration` thực hiện một lần di chuyển duy nhất từ Duende IdentityServer + SQL
Server sang các store của Authagonal. Cùng một engine có thể được dùng theo hai cách:

- **Hosted runner** (khuyến nghị): một background service bên trong host Authagonal của bạn, chạy
  việc di chuyển một lần khi triển khai, chỉ chạy trên node đang giữ quyền leader của cluster, mà không chặn quá trình khởi động.
- **CLI**: `tools/Authagonal.Migration.Cli`, dùng cho các lần chạy cục bộ/offline nhắm vào đích Table Storage.

SqlClient chỉ nằm trong gói này, nên các host không di chuyển dữ liệu sẽ không bao giờ phải kéo theo nó.

## Trước khi nâng cấp: hoàn tất đợt di chuyển còn dang dở {#before-you-upgrade-finish-an-unfinished-migration}

**Nếu một lần chạy di chuyển của bản phát hành hoặc bản dựng trước đó đã dừng, hoặc thất bại trước khi lượt MFA hoàn tất, hãy hoàn tất việc di chuyển bằng [CLI](#cli) của bản phát hành này trước khi máy chủ đã nâng cấp nhận đăng nhập.**

- **Vì sao.** Người dùng do lần chạy đó ghi có thể đã bật MFA mà chưa có yếu tố nào. Cho đến khi một lượt MFA thành công, máy chủ đã nâng cấp sẽ mời người dùng đó thiết lập mới sau khi nhập mật khẩu. Khi họ hoàn tất, ứng dụng xác thực ở nguồn sẽ không bao giờ được import.
- **Hosted runner không làm được việc này.** Nó chạy nền trong một máy chủ đã đang lắng nghe (mặc định nó khởi động sau 30 giây). Hãy tắt nó trong khi CLI chạy.
- **Bạn có bị ảnh hưởng không?** Có, nếu báo cáo của lần chạy thật gần nhất có lỗi `Mfa:`, hoặc lần chạy đó chưa bao giờ kết thúc. Để kiểm tra, chạy CLI của bản phát hành này với `--DryRun true`: `MfaCredentialsCreated` lớn hơn `0` nghĩa là vẫn còn yếu tố cần sao chép (yếu tố của người dùng chưa có ở đích cũng được tính). Nó cũng nêu tên, trong một cảnh báo, những ai đã có yếu tố riêng thay cho yếu tố của nguồn.

Chạy CLI cho đến khi nó thoát với `0`. Nếu CLI không ghi được vào đích của bạn, vì đích mã hóa PII hoặc không phải Azure Table Storage, hãy giữ cho các lượt đăng nhập không đến máy chủ đã nâng cấp cho đến khi hosted runner hoàn tất không có lỗi. Hãy đặt cho runner một `Migration:Version` mới: một bản phát hành trước v0.22.0 có thể đánh dấu một lần chạy là completed dù một lượt đã thất bại, và runner bỏ qua một version đã hoàn tất. Dù đích của bạn là gì, nó giữ marker đó trong Azure Table Storage, nên nó cần `Storage:ConnectionString` hoặc `Storage:TableServiceUri`. Trên một host SQL hoặc DynamoDB đăng ký provider của mình trước `AddAuthagonal`, như [Cài đặt](installation) trình bày, một trong hai thiết lập đó trong cấu hình của máy chủ cũng chuyển vòng khóa Data Protection của nó sang Azure Blob Storage, nên những người đang đăng nhập bị đăng xuất; nếu hiện nay máy chủ của bạn không chạy với thiết lập nào trong số đó, hãy chỉ đưa nó cho `AddAuthagonalDuendeMigration`, trong một `IConfiguration` riêng cũng chứa section `Migration`, và vòng khóa vẫn ở nguyên chỗ.

## Hosted runner {#hosted-runner}

Thêm nó sau `AddAuthagonal` (nó phụ thuộc vào các store, secret provider và quyền leader của cluster):

```csharp
builder.Services.AddAuthagonal(builder.Configuration, c => c.UseAzureStorage(blob, table));
builder.Services.AddAuthagonalDuendeMigration(builder.Configuration);

var app = builder.Build();
app.MapAuthagonalEndpoints();
app.MapAuthagonalDuendeMigration();   // GET /admin/migration/status
```

Lời gọi `Map` thứ hai là bắt buộc và tách biệt: gói này tham chiếu `Authagonal.Server`, nên
`MapAuthagonalEndpoints` không thể với tới nó. Thiếu lời gọi này, `GET /admin/migration/status` sẽ trả 404,
không thể phân biệt với việc policy `IdentityAdmin` từ chối bạn, và lần chạy sẽ ghi một cảnh báo lúc khởi động
nói rõ điều đó.

Cấu hình qua mục `Migration`:

```json
{
  "Migration": {
    "Enabled": true,
    "DryRun": false,
    "Version": "1",
    "UsersMode": "CreateOnly",
    "MigrateClients": true,
    "MigrateRefreshTokens": false,
    "LeaseWaitMinutes": 10,
    "StartupDelaySeconds": 30,
    "Source": { "ConnectionString": "Server=...;Database=Identity;..." }
  }
}
```

Runner sẽ:

1. Chờ `StartupDelaySeconds` (các dịch vụ nạp sẵn dữ liệu chạy xong trước; quá trình khởi động không bao giờ bị chặn).
2. Bỏ qua nếu đã có một marker `Completed`, không phải `DryRun`, cho `Version`.
3. Chờ tối đa `LeaseWaitMinutes` để trở thành leader của cluster (chỉ một pod chạy việc di chuyển).
4. Ghi một marker `Started`, chạy engine, rồi ghi một marker `Completed`/`Failed` kèm báo cáo.

Mất quyền leader giữa chừng sẽ hủy engine; leader mới sẽ chạy lại, điều này an toàn vì mọi lượt chạy đều
idempotent. Kiểm tra tiến độ tại `GET /admin/migration/status` (được bảo vệ bởi policy `IdentityAdmin`).

## CLI {#cli}

```bash
docker run authagonal-migration \
  --Source:ConnectionString "Server=sql.example.com;Database=Identity;User Id=...;Password=...;" \
  --Target:ConnectionString "DefaultEndpointsProtocol=https;AccountName=...;AccountKey=...;TableEndpoint=https://..." \
  --DryRun true --UsersMode CreateOnly
```

(Không có dấu phân tách `--` sau tên image.) Hoặc từ mã nguồn:

```bash
dotnet run --project tools/Authagonal.Migration.Cli -- \
  --Source:ConnectionString "Server=...;Database=...;" \
  --Target:ConnectionString "DefaultEndpointsProtocol=https;..." \
  --DryRun true
```

Dòng lệnh được kiểm tra trước khi kết nối tới hoặc ghi bất cứ thứ gì. Một đối số mà công cụ không biết, một tùy chọn thiếu giá trị hoặc một giá trị nó không đọc được (một công tắc được cho giá trị khác `true` hoặc `false`, một chế độ nó không có) sẽ được báo và công cụ thoát với mã `1`. Một công tắc đứng một mình nghĩa là `true`, `--dry-run` giống với `--DryRun`, và tên cũng như giá trị không phân biệt chữ hoa chữ thường. `--help` liệt kê các tùy chọn. Dry run không ghi gì vào đích và không tạo bảng nào trong đó.

## Những gì được di chuyển {#what-gets-migrated}

| Nguồn (SQL Server) | Đích | Ghi chú |
|---|---|---|
| `AspNetUsers` + `AspNetUserClaims` | Người dùng + chỉ mục email/tên | Id được giữ nguyên văn. Gộp claim: `given_name`→FirstName, `family_name`→LastName, `company`→CompanyName, `org_id`→OrganizationId (cả các biến thể xmlsoap); claim email bị bỏ; mọi thứ khác → thuộc tính tùy chỉnh. Kiểu claim được so sánh không phân biệt hoa thường, nên `Company`, `company` và `COMPANY` là một claim và mọi kiểu claim khác, chẳng hạn `Industry`, viết theo kiểu hoa thường nào cũng thành một thuộc tính tùy chỉnh; các claim được đọc theo thứ tự `Id` của claim và dòng cuối cùng của mỗi kiểu được ưu tiên. Hash mật khẩu null (người dùng chỉ dùng SSO bên ngoài) không thành vấn đề. Khi `AspNetUsers` ở nguồn có chúng, các cột `FirstName`, `LastName`, `DateCreated`, `IsBlocked`, `IsDeleted`, `ChangePassword` và `PhoneNumberConfirmed` cũng được mang theo (với lược đồ kiểu IdentityExpress; lược đồ Duende thuần không có các cột này vẫn được di chuyển như trước): cột `FirstName`/`LastName` không rỗng được ưu tiên hơn các claim `given_name`/`family_name`, người dùng bị chặn hoặc đã xóa được di chuyển ở trạng thái không hoạt động (`IsActive = false`, nên họ không thể đăng nhập), `DateCreated` trở thành ngày tạo của người dùng (nếu không thì là thời điểm di chuyển), `ChangePassword` buộc người dùng đổi mật khẩu ở lần đăng nhập bằng mật khẩu đầu tiên, và `PhoneNumberConfirmed` được giữ cùng với số điện thoại (xem bên dưới). Hash BCrypt, ASP.NET Identity V2 và ASP.NET Identity V3 (mọi PRF của Microsoft: HMAC-SHA1, SHA256, SHA512) xác minh được mà không cần thay đổi và được nâng cấp lên PBKDF2 gốc ở lần đăng nhập kế tiếp. |
| `AspNetUserLogins` | UserLogins | Một đăng nhập mà đích đã có trên người dùng khác thì ở nguyên đó, kèm cảnh báo; trong số nhiều dòng nguồn cho cùng một provider và key, dòng không bị xóa, rồi không bị chặn, rồi có user id nhỏ nhất được chọn |
| `AspNetRoles` + `AspNetUserRoles` | Role + liên kết role của người dùng | Bảng ánh xạ id role→tên phân giải các phân công cho người dùng |
| `ApiScopes` + `IdentityResources` | Scope | Các tên đã tồn tại (từ dữ liệu nạp sẵn) bị bỏ qua; claim của scope được sao chép |
| `Clients` của Duende + các bảng con | Client | Secret được gắn nhãn `SHA256$`/`SHA512$` theo độ dài digest (các loại khác bị bỏ kèm cảnh báo); secret hết hạn bị bỏ qua; client được nạp sẵn từ cấu hình được ưu tiên (bản di chuyển bị bỏ qua) |
| `ApiResources` của Duende | (làm phẳng) | Audience → các client do việc di chuyển tạo ra; claim của resource → các scope do việc di chuyển tạo ra |
| `SamlProviderConfigurations` | SamlProviders + SsoDomains | CSV `AllowedDomains` được tách thành các bản ghi tên miền SSO |
| `OidcProviderConfigurations` | OidcProviders + SsoDomains | Tách tên miền theo cùng cách |
| `AspNetUserTokens` (`AuthenticatorKey`, `RecoveryCodes`) | MfaCredentials | Secret TOTP base32→được bảo vệ (`duende-totp`); mã khôi phục được băm (`duende-rc-{n}`); chỉ cho người dùng có `TwoFactorEnabled`; được ghi trước dòng của người dùng mà lần chạy tạo ra; người dùng đã có ở đích với bất kỳ thông tin xác thực đã xác nhận nào bị bỏ qua |
| `PersistedGrants` của Duende (refresh token) | Grant | **Không thể thực hiện với Duende nguyên bản**, xem bên dưới. Cần `MigrateRefreshTokens` *và* `SourceGrantKeysAreUnhashed`; nếu không sẽ bị bỏ qua kèm cảnh báo và người dùng phải đăng nhập lại. |

### Đổi mật khẩu, xác nhận số điện thoại, claim và kiểu cột {#password-change-phone-confirmation-claims-and-column-types}

Các cột và claim `AspNetUsers` tùy chọn này được đọc khi nguồn có chúng; nguồn không có chúng vẫn được di chuyển như trước.

- **`ChangePassword` trở thành yêu cầu đổi mật khẩu bắt buộc.** Người dùng có cột `ChangePassword` được đặt (kiểu `bit`, hoặc một kiểu số nguyên mà giá trị khác 0 nghĩa là được đặt; cột không có hoặc giá trị NULL nghĩa là không đặt) sẽ được di chuyển kèm cờ `PasswordChangeRequired`. Cờ này không làm mật khẩu ngừng hoạt động mà chặn phiên đăng nhập: ở lần đăng nhập bằng mật khẩu đầu tiên của người dùng, sau khi đã qua mật khẩu và mọi bước MFA mà người dùng có hoặc phải đăng ký, hệ thống không cấp phiên nào và lần đăng nhập trả về `403` cùng `password_change_required` và một `resetToken` dùng một lần, cùng loại token mà email quên mật khẩu mang theo. Ứng dụng đăng nhập đưa người dùng từ câu trả lời đó tới trang đặt lại mật khẩu (`/reset-password?p=<token>&reason=password_change_required`), trang này nói rõ vì sao người dùng ở đó; đặt mật khẩu mới tại đó sẽ xóa cờ, và lần đăng nhập kế tiếp là một lần đăng nhập bình thường. Chỉ đăng nhập bằng mật khẩu mới bị chặn: đăng nhập SAML, OIDC và passkey thì không. Xem [Auth API](auth-api#login).
- **`PhoneNumberConfirmed` được mang sang** (đọc giống như `ChangePassword`) và admin API trả về nó cạnh `phone`: `phoneNumberConfirmed` trong các câu trả lời get, list, search, by-email và update (xem [Admin API](admin-api#users)). Token và userinfo không thay đổi: `phone_number_verified` không được phát ra.
- **Mọi kiểu claim bất kể hoa thường, trong đó có `Company` và `Industry`.** `Company`, `company` và `COMPANY` đều đặt tên công ty của người dùng, và mọi kiểu claim khác đều thành một thuộc tính tùy chỉnh bất kể hoa thường: `Industry`, `industry` và `INDUSTRY` thành một thuộc tính (theo cách viết của dòng claim được đọc sau cùng).
- **Cột cờ không đọc được làm lượt người dùng thất bại.** Một cột `ChangePassword`, `PhoneNumberConfirmed`, `IsBlocked` hoặc `IsDeleted` không phải `bit` cũng không phải kiểu số nguyên sẽ làm lượt người dùng thất bại và không ghi người dùng nào, thay vì di chuyển người dùng như thể cờ không được đặt.
- **Kiểu cột ở nguồn.** Cột `DateCreated` kiểu `datetimeoffset`, `datetime` hoặc `datetime2` đều được đọc (`datetime` và `datetime2` không mang độ lệch múi giờ và được đọc là UTC), và một cơ sở dữ liệu nguồn được tạo với collation phân biệt hoa thường (ví dụ `Latin1_General_100_CS_AS`) vẫn được di chuyển mà không mất gì. Bộ kiểm thử di chuyển một cơ sở dữ liệu cho mỗi kiểu.

### Một địa chỉ email, một người dùng {#one-email-address-one-user}

Authagonal giữ một người dùng cho mỗi địa chỉ email, so sánh không phân biệt hoa thường, còn nguồn Duende có thể có nhiều người. Lượt người dùng trao địa chỉ cho một người và bỏ qua những người còn lại, kèm cảnh báo nêu cả hai id:

1. người dùng đã có ở đích thì giữ địa chỉ, trừ khi `Upsert` chuyển họ sang địa chỉ khác;
2. với `CreateOnly`, dòng đã có ở đích không được ghi lại, nên nó không thể giành một địa chỉ mà nó không giữ ở đó;
3. ngoài ra, dòng nguồn chưa bị xóa thắng dòng đã xóa, rồi dòng không bị chặn thắng dòng bị chặn, rồi id nhỏ nhất theo thứ tự ordinal.

Dòng bị đích từ chối được thử lại sau các dòng khác, chừng nào việc đó còn giúp ghi thêm một dòng, nên với `Upsert`, địa chỉ mà một người dùng đã bỏ sẽ đến với người đang giữ nó, bất kể ai được ghi trước. Hai người dùng đã đổi địa chỉ cho nhau sẽ chặn lẫn nhau; cả hai được báo cáo và giữ nguyên.

Với người dùng bị bỏ qua và chưa có dòng ở đích, không có gì gắn với id của họ được ghi (đăng nhập bên ngoài, MFA, refresh token), và mỗi lượt tính phần để lại là đã bỏ qua. Người dùng bị bỏ qua đã có dòng thì giữ nguyên dòng đó: không điều gì khác mà nguồn nói về dòng ấy được áp dụng, kể cả vô hiệu hóa, dù đăng nhập, yếu tố và refresh token của họ vẫn được sao chép. Cảnh báo nêu rõ điều này. Dòng bị bỏ qua là cảnh báo, không phải lỗi: lần chạy hoàn tất và CLI thoát với `0`, vì vậy hãy đọc các cảnh báo trong báo cáo. Để trao địa chỉ cho dòng khác, hãy sửa email ở nguồn (và xóa người đang giữ khỏi đích, nếu đã có ở đó) rồi chạy lại.

### Người dùng hai yếu tố {#two-factor-users}

`TwoFactorEnabled` được chuyển thành `MfaEnabled` dù có sao chép được yếu tố hay không. Chỉ khóa trình xác thực và mã khôi phục được di chuyển, và chỉ cho người dùng đang bật xác thực hai yếu tố: ASP.NET Identity tạo khóa ngay lần đầu người dùng mở trang thiết lập của nó, nên khi xác thực hai yếu tố đang tắt, khóa có thể chưa bao giờ được xác minh, và cả khóa lẫn mã khôi phục đều không được sao chép. Trong ASP.NET Identity, xác thực hai yếu tố mà không có khóa trình xác thực thường có nghĩa là mã qua email hoặc SMS, vốn không có gì để sao chép. Tắt MFA cho những người dùng đó sẽ gỡ bỏ một lớp bảo vệ họ đã có, nên nó vẫn bật: ở lần đăng nhập kế tiếp (bằng mật khẩu, hoặc qua một kết nối SAML hay OIDC có thử thách MFA), họ được yêu cầu thiết lập một yếu tố trước khi nhận phiên, bất kể `MfaPolicy` của client là gì. Cho đến lúc đó, chỉ riêng yếu tố thứ nhất của họ quyết định ai được đăng ký.

Người dùng mà lần chạy tạo ra nhận khóa trình xác thực và mã khôi phục trước dòng của họ, nên lần chạy có thể ghi vào một đích đang phục vụ đăng nhập. Thứ tự tương tự áp dụng khi `Upsert` bật MFA cho một người dùng đã có ở đó. Nếu một yếu tố không lưu được, dòng không được ghi, lượt người dùng thất bại, và chạy lại sẽ hoàn tất nó. Cho đến khi lượt MFA ở cuối xử lý tới họ, một người dùng bật xác thực hai yếu tố ở nguồn trong lúc lần chạy đang đọc người dùng vẫn có thể bật MFA mà không có yếu tố, cũng như một người dùng mà [một lần chạy trước đã để lại như vậy](#before-you-upgrade-finish-an-unfinished-migration).

Chạy lại với `Upsert` không tắt MFA của người dùng đang bật MFA và có yếu tố đã xác nhận ở đích, bất kể nguồn ghi gì. Vì vậy, tắt xác thực hai yếu tố ở nguồn sau khi người dùng đó đã được di chuyển sẽ không tác động đến họ; hãy đặt lại ở đích nếu đó là điều bạn muốn.

**Hạn chế đã biết: tài khoản do bản phát hành hoặc bản dựng trước di chuyển.** Lần chạy đó sao chép khóa và mã khôi phục của người dùng đang tắt xác thực hai yếu tố, và lần chạy lại với `Upsert` của nó có thể tắt MFA dù ở đích đã đăng ký yếu tố. Chạy bản phát hành này không thay đổi cả hai. Đối tượng cần xem là người dùng ở nguồn có `TwoFactorEnabled` là false; `GET /api/v1/profile/{userId}/mfa` cho biết ai cần xử lý:

- `enabled` là `false` trong khi `methods` liệt kê một yếu tố có tên không kết thúc bằng `(pending)`: MFA đang tắt dù có yếu tố trong hồ sơ, và chỉ mật khẩu cũng có thể thêm phương thức đăng nhập.
- `methods` liệt kê id `duende-totp` hoặc `duende-rc-{n}`: khóa của nguồn hoặc mã khôi phục đang nằm trên tài khoản, và được chấp nhận làm yếu tố thứ hai khi MFA bật.

`DELETE /api/v1/profile/{userId}/mfa` gỡ mọi yếu tố, tắt MFA và kết thúc các phiên của người dùng; với chính sách `Required`, họ đăng ký lại ở lần đăng nhập tiếp theo. `DELETE /api/v1/profile/{userId}/mfa/{credentialId}` gỡ một yếu tố.

Lần chạy cảnh báo kèm số người dùng mà nó mang sang với MFA đang bật và không có yếu tố (một lần thiết lập yếu tố chưa bao giờ hoàn tất không được tính là một yếu tố) cùng id của 20 người đầu tiên (theo thứ tự id), để bạn có thể báo trước cho họ hoặc đặt lại cho họ.

## Tùy chọn {#options}

| Tùy chọn | Mặc định | Mô tả |
|---|---|---|
| `Enabled` | `false` | Công tắc chính cho hosted runner |
| `DryRun` | `false` | Duyệt nguồn và tạo báo cáo kiểm tra đầy đủ (bộ ký tự/độ dài id, email trùng lặp, danh mục bảng/cột, số lượng theo từng lượt) mà không ghi gì. Số người dùng, số đăng nhập và các cảnh báo xung đột của nó là của một lần chạy thật trên đích ở trạng thái hiện tại, với một ngoại lệ: dry run không sửa chỉ mục nào, nên khi một người dùng ở đích không được lập chỉ mục theo email dùng chung một địa chỉ, nó có thể nêu người kia là người được giữ địa chỉ |
| `Version` | `"1"` | Marker của lần chạy. Tăng giá trị để chạy lại một đợt quét phần chênh lệch. Chỉ marker `Completed`, không phải `DryRun`, mới chặn việc chạy lại |
| `UsersMode` | `CreateOnly` | `CreateOnly` bỏ qua người dùng đã tồn tại; `Upsert` ghi đè. **Không bao giờ dùng `Upsert` sau khi chuyển đổi**: nó ghi dữ liệu nguồn đè lên những gì đã thay đổi ở đây từ đó (mật khẩu, khóa tài khoản, vô hiệu hóa, security stamp, các trường hồ sơ). MFA vẫn bật cho người dùng có yếu tố đã xác nhận ở đây. [Những gì bị ghi đè](#what-an-upsert-rerun-overwrites). |
| `MigrateClients` | `true` | Di chuyển các OAuth client. Client được nạp sẵn từ cấu hình luôn được ưu tiên và client đã tồn tại bị bỏ qua |
| `MigrateRefreshTokens` | `false` | Bao gồm các refresh token đang hoạt động. Cần `SourceGrantKeysAreUnhashed` |
| `SourceGrantKeysAreUnhashed` | `false` | Khẳng định rằng `PersistedGrants.Key` ở nguồn chứa handle nguyên văn. Chỉ đúng với một bản fork có grant store tùy chỉnh |
| `Source:ConnectionString` | *(không có)* | Kết nối tới SQL Server Duende nguồn |
| `MaxDegreeOfParallelism` | `32` | Mức đồng thời ghi có giới hạn cho các lượt có khối lượng lớn (người dùng, đăng nhập bên ngoài, MFA, refresh token). Hãy giảm nó với các tài khoản nhỏ hoặc dễ bị giới hạn tần suất; `1` là hoàn toàn tuần tự |
| `LeaseWaitMinutes` | `10` | Hosted runner: thôi chờ quyền leader của cluster sau khoảng thời gian này; một lần khởi động lại sau đó sẽ thử lại |
| `StartupDelaySeconds` | `30` | Hosted runner: độ trễ trước khi bắt đầu, để các dịch vụ nạp sẵn dữ liệu chạy xong và quá trình khởi động không bị chặn |

## Idempotency và đợt quét phần chênh lệch {#idempotency--delta-sweeps}

Mọi lượt chạy đều idempotent (bỏ qua nếu đã tồn tại, id MFA tất định), nên việc di chuyển có thể chạy lại một cách an toàn. Một lần chạy bị dừng giữa lúc ghi dòng của một người dùng và chỉ mục email của họ khiến không thể tìm người dùng đó theo email cho đến lần chạy kế tiếp, lần này sẽ lập chỉ mục cho họ.
Hãy chạy nó trước thời điểm chuyển đổi vài ngày, rồi tăng `Version` cho một đợt quét phần chênh lệch cuối cùng sát thời điểm chuyển đổi để lấy
những người dùng đã đăng ký kể từ đó. Các bản ghi đã tồn tại bị bỏ qua (hoặc được cập nhật khi dùng `Upsert`), không bao giờ bị nhân đôi.

Mỗi lần chỉ chạy một đợt di chuyển: không chạy CLI song song với hosted runner, cũng không chạy hai CLI cùng lúc. Một lần chạy phát hiện rằng lần chạy khác vừa ghi dòng của một người dùng sẽ thu hồi lại các yếu tố mà nó đã ghi cho người dùng đó, và đó cũng là các yếu tố của lần chạy kia. Lượt MFA của nó sao chép chúng lại, nhưng nếu lượt người dùng của nó thất bại, người dùng bị để lại với MFA đang bật và không có yếu tố.

### Những gì một lần chạy lại với `Upsert` ghi đè {#what-an-upsert-rerun-overwrites}

Với người dùng đã có ở đích, một lần chạy lại với `Upsert` thay bản ghi người dùng bằng bản ghi dựng từ nguồn. Không có gì được trộn, nên mọi thay đổi ở đây kể từ đó đều mất:

- **Mật khẩu**: hash của nguồn. Mật khẩu đặt hoặc đặt lại ở đây sẽ mất, và người dùng không có mật khẩu ở nguồn thì sau đó không có mật khẩu. Thay đổi mật khẩu hoặc claim còn đang chờ xác nhận địa chỉ bị bỏ.
- **Security stamp**: của nguồn, hoặc giá trị mới nếu nguồn không có.
- **Khóa tài khoản và số lần sai**: thời điểm hết khóa, việc có áp dụng khóa hay không và số lần đăng nhập sai là của nguồn, nên khóa đặt ở đây được gỡ.
- **Việc vô hiệu hóa bị hoàn tác**: người dùng hoạt động trừ khi nguồn đặt `IsBlocked` hoặc `IsDeleted` cho họ.
- **Việc xóa qua SCIM bị hoàn tác**: dấu xóa được gỡ, cùng với external id và thông tin client SCIM nào đã tạo người dùng, nên client đó không còn thấy họ trên các endpoint SCIM toàn tenant.
- **Email và việc xác nhận**: địa chỉ và `EmailConfirmed` của nguồn. Một tài khoản đang chờ [địa chỉ đã đổi](scim#a-change-of-address) bởi một thư mục được chứng minh thì tiếp tục chờ, trừ khi nguồn có địa chỉ mà nó đã được chứng minh lần gần nhất.
- **Trường hồ sơ**: tên, họ, công ty, id tổ chức và thuộc tính tùy chỉnh là theo cột và claim của nguồn, nên thuộc tính thêm ở đây bị xóa. Số điện thoại, việc xác nhận nó và yêu cầu đổi mật khẩu cũng theo nguồn. Locale và thời điểm đăng nhập gần nhất bị xóa, và ngày tạo là `DateCreated` của nguồn, hoặc thời điểm chạy.
- **Vai trò**: theo `AspNetUserRoles` của nguồn. Vai trò cấp ở đây bị gỡ, và vai trò đã gỡ ở đây quay lại.
- **Việc đặt lại MFA bị hoàn tác**: với người dùng đang bật xác thực hai yếu tố ở nguồn và chưa đăng ký yếu tố nào ở đây kể từ khi đặt lại, khóa authenticator và mã khôi phục của nguồn được ghi lại và MFA được bật. Mã khôi phục đã dùng ở đây lại dùng được.

MFA vẫn bật với người dùng có yếu tố đã xác nhận ở đây, các đăng nhập bên ngoài thêm ở đây vẫn còn, và lần chạy không ghi tư cách thành viên tổ chức.

Một lần chạy lại `CreateOnly` sau khi đặt lại như vậy cũng ghi lại các yếu tố đó, nhưng để MFA tắt, và khi đó việc thiết lập ứng dụng authenticator được trả lời `409`. Hãy đặt lại người dùng một lần nữa để xóa chúng.

Người dùng đã xóa ở đây không còn ở đích, nên một lần chạy lại, ở cả hai chế độ, sẽ tạo lại họ.

**Đừng chạy lại việc di chuyển sau khi đã đưa vào sử dụng.** Nếu bắt buộc, trước hết hãy tắt ở nguồn những người dùng đã bị vô hiệu hóa hoặc xóa ở đây: đặt `IsBlocked` hoặc `IsDeleted` nếu nguồn có các cột đó, hoặc đưa họ ra khỏi nguồn, khi đó bản ghi của họ ở đây giữ nguyên.

## Những gì KHÔNG được di chuyển {#what-is-not-migrated}

- **Refresh token đang hoạt động, với Duende nguyên bản.** `DefaultGrantStore` của Duende không bao giờ lưu
  handle của refresh token: `PersistedGrants.Key` chứa `base64(SHA-256(handle + ":" + grantType))`, và
  handle được xuất trình sẽ lại được băm khi tra cứu. Vì vậy không thể khôi phục handle từ cơ sở dữ liệu
  nguồn, và các dòng được di chuyển sẽ vĩnh viễn không đổi được, điều này còn tệ hơn là không di chuyển,
  vì báo cáo tính chúng là đã tạo và sự cố chỉ lộ ra ở lần refresh token đầu tiên sau khi chuyển đổi.
  Hãy lên kế hoạch chuyển đổi với một lần đăng nhập lại, hoặc chạy một lớp đệm đọc kép trong khoảng
  thời gian chuyển tiếp. `SourceGrantKeysAreUnhashed` chỉ tồn tại cho một bản fork có grant store
  lưu handle nguyên văn, và bản fork đó cũng tự chịu trách nhiệm chuyển `PersistedGrants.Data` từ
  dạng `RefreshToken` của Duende sang `RefreshTokenData`.
- **Token và nhóm SCIM**, **bản ghi cấp phát người dùng**: không có tương đương trong Duende; bắt đầu từ trống. Nếu ứng dụng của bạn đã có những người được di trú, ứng dụng phải trả lời `/try` cho họ với `alreadyExists: true`, nếu không lần cấp phát đầu tiên thất bại sẽ xóa tài khoản ứng dụng của họ (xem [Các ứng dụng người dùng đã có từ trước](provisioning#apps-the-user-already-had)).
- **Khóa ký**: không được tự động hóa. Để giữ cho các token hiện có còn hiệu lực qua thời điểm chuyển đổi, hãy export khóa
  ký RSA từ Duende và import nó vào bảng `SigningKeys` sát thời điểm chuyển đổi.

## Chiến lược chuyển đổi {#cutover-strategy}

Bạn đang nâng cấp một bản triển khai mà một lần chạy di chuyển trước đó chưa hoàn tất? Hãy đọc [Trước khi nâng cấp](#before-you-upgrade-finish-an-unfinished-migration) trước.

1. Triển khai ở trạng thái chưa kích hoạt (`Enabled=false`).
2. `Enabled=true, DryRun=true` → khởi động lại → xem lại báo cáo tại `/admin/migration/status`.
3. `DryRun=false` → khởi động lại → xác minh marker là `Completed` + kiểm tra ngẫu nhiên vài lần đăng nhập.
4. Tăng `Version` cho đợt quét phần chênh lệch cuối cùng, rồi trỏ lại các client/BFF sang Authagonal. **Hãy dự kiến một
   lần buộc đăng nhập lại**, xem ở trên.
5. Theo dõi; quay lui = trỏ lại về bản triển khai Duende chưa bị đụng tới.

## Import người dùng từ NDJSON {#ndjson-user-import}

Một nguồn import thứ hai, độc lập, trong cùng gói `Authagonal.Migration`: một tệp NDJSON phẳng
(mỗi dòng một đối tượng JSON) thay vì một kết nối cơ sở dữ liệu trực tiếp, và chỉ có người dùng, không có client, role,
scope hay cấu hình liên kết. Được xây dựng để di chuyển bảng người dùng riêng của một ứng dụng cũ (một store
ASP.NET Identity tự viết, một bảng Rails/Devise được export sang bcrypt, một ứng dụng Node dùng scrypt, ...) để mọi người
tiếp tục đăng nhập bằng mật khẩu cũ trong khi mật khẩu được băm lại một cách trong suốt sang PBKDF2 gốc ở lần
đăng nhập thành công kế tiếp, cùng cơ chế băm lại lười mà công cụ import Duende ở trên dựa vào.

### Lược đồ bản ghi {#record-schema}

Mỗi dòng một đối tượng JSON. `email` là trường bắt buộc duy nhất; mọi trường khác đều tùy chọn. **Các trường cấp
cao nhất không xác định sẽ làm dòng đó thất bại** (mặc định là nghiêm ngặt) trừ khi truyền `--AllowUnknownFields true`.

| Trường | Kiểu | Ghi chú |
|---|---|---|
| `email` | string | Bắt buộc. Phải là một địa chỉ email hợp lý. Khóa trùng lặp không phân biệt hoa thường. |
| `username` | string | Không có cột `AuthUser` riêng, được lưu trong `CustomAttributes["username"]`. |
| `givenName` | string | → `AuthUser.FirstName` |
| `familyName` | string | → `AuthUser.LastName` |
| `displayName` | string | Không có cột riêng, được lưu trong `CustomAttributes["displayName"]`. |
| `emailVerified` | bool | → `AuthUser.EmailConfirmed`. Mặc định là `false` khi vắng mặt. |
| `passwordHash` | string | → `AuthUser.PasswordHash`, được lưu **nguyên văn**. Mọi định dạng mà `PasswordHasher` nhận diện khi đăng nhập (bcrypt `$2a$`/`$2b$`/`$2x$`/`$2y$`, ASP.NET Identity V3, scrypt `$s2$`) đều xác minh được mà không cần thay đổi và từ đó được nâng cấp lên PBKDF2 gốc. Không được kiểm tra gì ngoài việc không rỗng; một hash sai định dạng đơn giản là không xác minh được khi đăng nhập, giống như khi không di chuyển. Bỏ qua với người dùng chỉ dùng SSO / không mật khẩu. |
| `roles` | string[] | → `AuthUser.Roles` |
| `organizationId` | string | → `AuthUser.OrganizationId` |
| `attributes` | object (string→string) | Được gộp vào `AuthUser.CustomAttributes` |
| `phoneNumber` | string | → `AuthUser.Phone` |
| `disabled` | bool | → `AuthUser.IsActive = !disabled`. Mặc định là đang hoạt động khi vắng mặt. Tắt một tài khoản đang có cũng chấm dứt các liên kết đã gửi cho nó qua thư, xem bên dưới. |
| `createdAt` | string (ISO 8601) | → `AuthUser.CreatedAt`. Mặc định là thời điểm import khi vắng mặt. |
| `externalId` | string | → `AuthUser.ExternalId`, cũng là trường mà công cụ import Duende dùng để chứa id người dùng của cơ sở dữ liệu nguồn. |

Khi `--OnDuplicate update` tắt một tài khoản đang hoạt động (`"disabled": true`), các liên kết đặt lại mật khẩu,
lời mời và xác minh email đã gửi cho nó qua thư ngừng hoạt động, và vẫn không dùng được nếu tài khoản được
bật lại: việc import cấp cho tài khoản một security stamp mới và xóa các grant đặt lại mật khẩu và lời mời của nó.
Import lại cùng bản ghi đó không thay đổi cả hai điều này. Chỉ các liên kết bị chấm dứt; khác với việc quản trị viên
vô hiệu hóa, việc import không thu hồi các grant khác của tài khoản, chẳng hạn refresh token.

Tệp ví dụ (5 dòng):

```ndjson
{"email":"ada.lovelace@legacy.example.com","givenName":"Ada","familyName":"Lovelace","passwordHash":"$2b$12$KIXQ8N6Qe0m6b6b6b6b6bOQe0m6b6b6b6b6b6b6b6b6b6b6b6b6b6","roles":["admin"],"organizationId":"org-legacy-1","externalId":"42"}
{"email":"bob@legacy.example.com","emailVerified":true,"attributes":{"dept":"eng"},"createdAt":"2019-03-04T00:00:00Z"}
{"email":"carol@legacy.example.com","disabled":true,"phoneNumber":"+61400000000"}
{"email":"dave@legacy.example.com","username":"dave1998","displayName":"Dave K."}
{"email":"erin@legacy.example.com"}
```

### CLI {#cli-1}

```bash
dotnet run --project tools/Authagonal.Migration.Cli -- import-ndjson-users \
    --Input ./users.ndjson \
    --Target:ConnectionString "DefaultEndpointsProtocol=https;AccountName=...;AccountKey=...;TableEndpoint=https://..." \
    --DryRun true \
    --OnDuplicate skip \
    --BatchSize 500 \
    --AllowUnknownFields false \
    --ContinueOnError false \
    --AllowPlaintextPii true
```

Cùng đích (Azure Table Storage) và cùng cổng chặn PII dạng văn bản thuần như CLI Duende ở trên: nguồn này ghi
các dòng `AuthUser` thẳng vào Table Storage mà không có `IFieldCipher`/`IIndexTokenizer` do host đăng ký, nên
nó từ chối chạy trừ khi `--AllowPlaintextPii true` xác nhận rằng đích không cấu hình thứ nào trong hai thứ đó (hoặc bạn
nối `NdjsonUserImportEngine` vào DI container của chính host, nơi các điểm mở rộng đó được phân giải).
Khác với CLI Duende, không có cổng `--AllowPlaintextSecrets`: nguồn này không bao giờ ghi seed TOTP của MFA
hay secret của OAuth client, chỉ ghi các trường hồ sơ người dùng và một hash mật khẩu được lưu nguyên văn.

### Tùy chọn {#options-1}

| Tùy chọn | Mặc định | Mô tả |
|---|---|---|
| `--Input` | *(bắt buộc)* | Đường dẫn tới tệp NDJSON |
| `--Target:ConnectionString` | *(bắt buộc)* | Chuỗi kết nối Azure Table Storage |
| `--DryRun` | `false` | Phân tích + kiểm tra mọi dòng, giải quyết trùng lặp với đích, và tạo báo cáo đầy đủ, không ghi gì |
| `--OnDuplicate` | `skip` | Cách xử lý một dòng có email (không phân biệt hoa thường) đã trùng với một người dùng hiện có: `skip` (giữ nguyên, idempotent), `update` (gộp các trường có trong dòng vào người dùng hiện có), hoặc `fail` (hủy ngay toàn bộ lần chạy) |
| `--BatchSize` | `500` | Số dòng giữa hai dòng log tiến độ. Không phải cơ chế gom lô khi ghi: `IUserStore` không có API hàng loạt, nên mỗi lần import/cập nhật vẫn là một lời gọi store |
| `--AllowUnknownFields` | `false` | Chấp nhận và bỏ qua các thuộc tính JSON cấp cao nhất nằm ngoài lược đồ ở trên, thay vì làm dòng đó thất bại |
| `--ContinueOnError` | `false` | Thoát với mã 0 ngay cả khi một hoặc nhiều dòng không phân tích/kiểm tra được. Không áp dụng cho `--OnDuplicate fail`, vốn luôn hủy lần chạy bất kể cờ này |

### Kết quả tóm tắt và mã thoát {#summary-output--exit-codes}

Báo cáo được in ra dưới dạng JSON: `TotalLines`, `Imported`, `Updated`, `Skipped`, `Failed`, và 20
`Failures` đầu tiên (`LineNumber` + `Reason`). Dòng trống không được tính ở đâu cả. Mã thoát:

- `0`: thành công (hoặc `--ContinueOnError true` với một hoặc nhiều dòng thất bại)
- `1`: một hoặc nhiều dòng không phân tích/kiểm tra được, và `--ContinueOnError` không được đặt
- `2`: lần chạy bị hủy: `--OnDuplicate fail` gặp một email đã tồn tại

Thiếu một tùy chọn bắt buộc hoặc một đối số mà công cụ không hiểu cũng thoát với mã `1`, trước khi kết nối tới bất cứ thứ gì.

### Idempotency {#idempotency}

Giá trị mặc định `--OnDuplicate skip` khiến việc chạy lại với một tệp không đổi không có tác dụng gì ở lần thứ hai:
mọi dòng có email đã tồn tại được tính là bị bỏ qua và không có gì được ghi. `update` cũng an toàn khi
chạy lại (nó luôn áp dụng lại cùng các trường); `fail` dành cho một lần import duy nhất không bao giờ được
âm thầm va chạm với các tài khoản hiện có.

### Những gì KHÔNG được import {#what-is-not-imported}

- **Role, scope, OAuth client, cấu hình liên kết.** Nguồn này chỉ có người dùng: xem công cụ import
  Duende ở trên nếu bạn cũng cần những thứ đó.
- **Thông tin xác thực MFA, đăng nhập bên ngoài.** Không thuộc lược đồ; hãy thêm chúng qua các flow thiết lập MFA
  / SSO tiêu chuẩn sau khi import.
