---
layout: default
title: Sao lưu & khôi phục
locale: vi
---

# Sao lưu & khôi phục

Authagonal cung cấp hai công cụ CLI để sao lưu và khôi phục dữ liệu Azure Table Storage. Cả hai đều là ứng dụng console .NET trong thư mục `tools/`, và cả hai đều là lớp bọc mỏng bên ngoài gói NuGet `Authagonal.Backup`. Các host cần sao lưu theo lịch, đa tenant, hoặc không dựa trên hệ thống tệp có thể dùng trực tiếp thư viện (xem [Dùng thư viện](#using-the-library)).

## Sao lưu {#backup}

```bash
dotnet run --project tools/Authagonal.Backup -- \
  --connection-string "DefaultEndpointsProtocol=https;..." \
  --output ./backups
```

### Tùy chọn {#options}

| Tùy chọn | Mô tả |
|---|---|
| `--connection-string <conn>` | Connection string của Azure Table Storage (hoặc đặt biến môi trường `STORAGE_CONNECTION_STRING`) |
| `--output <dir>` | Thư mục đầu ra (mặc định: `./backups`) |
| `--incremental` | Chỉ sao lưu các entity đã thay đổi kể từ lần sao lưu trước |
| `--tables <t1,t2,...>` | Danh sách bảng phân cách bằng dấu phẩy (mặc định: mọi bảng của Authagonal) |
| `--prefix <prefix>` | Tiền tố tên bảng (cho lưu trữ đa tenant) |
| `--gzip` | Nén các tệp sao lưu bằng gzip (`.jsonl.gz`) |
| `--encryption-key <base64>` | Khóa mã hóa khóa (KEK) AES-256 dài 32 byte. Mã hóa mọi tệp dữ liệu và tệp `_tombstones`. Hãy giữ nó **bên ngoài** đích sao lưu. Cũng đọc từ `BACKUP_ENCRYPTION_KEY` (nên dùng cách này; xem bên dưới). |
| `--manifest-key <base64>` | Khóa HMAC dài ≥32 byte. Ký manifest để bước khôi phục chứng minh được rằng các hash đã ghi không bị viết lại cùng với các tệp. Hãy giữ nó **bên ngoài** đích sao lưu. Cũng đọc từ `BACKUP_MANIFEST_KEY` (nên dùng cách này; xem bên dưới). |
| `--dry-run` | Hiển thị những gì sẽ được sao lưu mà không ghi |

Cả hai công cụ đều kiểm tra toàn bộ dòng lệnh trước khi kết nối tới bất cứ thứ gì. Một đối số chúng không biết, một tùy chọn thiếu giá trị hoặc một giá trị chúng không đọc được (một công tắc được cho giá trị khác `true` hoặc `false`, một `--mode` không xác định) sẽ được báo và công cụ thoát với mã `1`. Một công tắc đứng một mình nghĩa là `true`, `--DryRun` giống với `--dry-run`, tên và giá trị của công tắc và chế độ không phân biệt chữ hoa chữ thường, `--name=value` dùng được như `--name value`, và `--help` liệt kê các tùy chọn.

### Định dạng đầu ra {#output-format}

Mỗi lần sao lưu tạo một thư mục gắn dấu thời gian:

```
backups/
  20260329-120000/          (full backup)
    Users.jsonl
    Clients.jsonl
    Grants.jsonl
    ...
    _manifest.json
  20260329-180000-incr/     (incremental, compressed)
    Users.jsonl.gz
    _tombstones.jsonl.gz
    _manifest.json
```

Với `--prefix`, các bản sao lưu được lồng sâu thêm một cấp, dưới tiền tố: `backups/acmecorp/20260329-120000/`.
Chính điều này giúp bản sao lưu đầy đủ của hai tenant cùng rơi vào một thư mục `--output` trong cùng
một giây không bị đụng nhau. Bản thân backup id vẫn chỉ là một dấu thời gian `yyyyMMdd-HHmmss[-incr]` trần với
độ phân giải một giây và không chứa tiền tố, nên nếu không lồng thư mục, hai tiền tố được sao lưu trong
cùng một giây sẽ nhận id giống hệt nhau và do đó cùng một thư mục. Trỏ `--input` vào
thư mục lồng đó để khôi phục từ nó (`--input backups/acmecorp/20260329-120000`); các lần chạy không có tiền tố
không bị ảnh hưởng và giữ bố cục phẳng như trên.

Mỗi tệp `.jsonl` chứa một đối tượng JSON trên mỗi dòng (mỗi đối tượng ứng với một entity trong bảng). Với `--gzip`, các tệp được nén thành `.jsonl.gz`. `_manifest.json` ghi lại backup id, dấu thời gian, chế độ (`full` hoặc `incremental`), kiểu nén, watermark tăng dần, số entity theo từng bảng, số tombstone, những bảng nào (nếu có) được đọc qua change-log (`ChangeLogTables`, null nghĩa là có độ phủ quét toàn bộ), và hash SHA-256 của các tệp để kiểm tra tính toàn vẹn.

Bản sao lưu tăng dần cũng ghi một tệp `_tombstones.jsonl(.gz)` ghi lại các thao tác xóa kể từ watermark: mỗi dòng ứng với một hàng bị xóa, gồm `Table`, `PartitionKey`, `RowKey` và `DeletedAt`. Bước khôi phục phát lại các dòng này để hàng đã xóa không bị sống lại (xem [Phát lại tombstone](#tombstone-replay)).

Giá trị entity được giữ nguyên chính xác qua vòng sao lưu và khôi phục: mỗi hàng được sao lưu mang một dấu định dạng `"@v"` và một chú thích `"{column}@odata.type"` tường minh (`Edm.Guid`, `Edm.DateTime`, `Edm.Binary`, `Edm.Int64`, `Edm.Double`) cho mọi cột mà JSON không thể biểu diễn một cách không mơ hồ, nên bước khôi phục ghi lại đúng kiểu gốc thay vì giá trị bị chuyển thành chuỗi hoặc bị suy luận lại.

### Kiểm tra tính toàn vẹn {#integrity-verification}

Mỗi manifest sao lưu có một từ điển `FileHashes` ánh xạ tên tệp tới hash SHA-256 của chúng. Bước khôi phục kiểm tra toàn bộ bản sao lưu trước khi thay đổi bất cứ thứ gì: mọi tệp trong phạm vi, kể cả tệp tombstone, được sao chép vào một tệp tạm, được kiểm tra với hash đã ghi, được giải mã, giải nén và phân tích từng dòng, và sau đó các hàng được ghi từ chính các bản sao đó, nên những byte được kiểm tra chính là những byte được ghi. Một tệp không qua được bất kỳ bước nào trong số này, một tệp dữ liệu không có trong manifest, hay một tệp có trong manifest nhưng thiếu trong kho đều khiến bước khôi phục bị từ chối mà đích không bị đụng tới, và thông báo nêu tên tệp. `--dry-run` chạy cùng các bước kiểm tra. Các bản sao lưu được ghi trước khi có tính năng hash toàn vẹn (không có `FileHashes`) không thể được kiểm tra và bị từ chối trừ khi có `--allow-unverified`. Một bản sao lưu không ghi nhận được gì (mọi bảng và số tombstone đều bằng 0) không ghi tệp nào nên không có hash; nó khôi phục được mà không cần tùy chọn đó, và một tệp tìm thấy trong đó bị từ chối vì không được liệt kê. Một backup id không có manifest và không có tệp nào bị từ chối là không tìm thấy, bất kể đặt tùy chọn nào. Một bản sao lưu mà manifest ghi có hàng cho một bảng trong phạm vi nhưng bảng đó không có tệp dữ liệu sẽ bị từ chối ở mọi chế độ khôi phục, dù việc kiểm tra đang bật hay tắt; `--tables` có thể khôi phục các bảng khác, trừ khi manifest còn ghi một hash cho tệp bị thiếu, điều này từ chối toàn bộ bước khôi phục khi việc kiểm tra đang bật. Merge và rollup cũng từ chối đầu vào như vậy, và cả đầu vào mà tệp dữ liệu của một bảng được ghi là có hàng lại không chứa hàng nào. Một bản sao lưu mà manifest ghi có thao tác xóa nhưng không có tệp tombstone bị từ chối ở cùng những chỗ đó, vì nếu không các hàng đã xóa sẽ vẫn còn; `--tables` không gỡ bỏ điều này. `RestoreOptions.ApplyTombstones = false` khôi phục các hàng của nó mà không áp dụng các thao tác xóa (`Authagonal.Restore` không có tùy chọn cho việc này), trừ khi manifest ghi một hash cho tệp bị thiếu và việc kiểm tra đang bật. Có thể tắt việc kiểm tra bằng code qua `RestoreOptions.VerifyIntegrity` (mặc định `true`); các tệp vẫn được đọc và phân tích toàn bộ trước khi có gì thay đổi.

Trước khi đụng tới bảng đầu tiên, mọi tên bảng mà bước khôi phục sẽ ghi, kể cả `--prefix`, được kiểm tra theo quy tắc của Azure (3 đến 63 chữ cái và chữ số, không bắt đầu bằng chữ số, và không phải `tables`), cả khi chạy dry run.

Sau đó các bảng được áp dụng lần lượt từng bảng theo thứ tự của tập bảng (`Users` trước), các thao tác xóa của mỗi bảng sau các hàng của nó. Nếu dịch vụ lưu trữ lỗi giữa chừng, thông báo lỗi nêu tên các bảng đã hoàn tất, bảng đang làm dở và các bảng chưa bắt đầu; hãy chạy lại bước khôi phục sau khi đã sửa nguyên nhân. Một hàng đơn lẻ bị dịch vụ từ chối (phản hồi 4xx) được tính là một lỗi và bước khôi phục tiếp tục. Dry run không thể dự đoán một lần từ chối, nên số đếm của nó có thể khác với lần chạy thật: nó tính hàng đó là đã khôi phục, và nếu hàng đó đã bị xóa rồi được tạo lại thì nó bỏ qua thao tác xóa, thao tác mà lần chạy thật áp dụng khi hàng mới bị từ chối. Thư mục tạm (`TMPDIR`) cần đủ chỗ cho tất cả các tệp trong phạm vi cùng một lúc, theo kích thước lưu trữ của chúng. Các bản sao chứa đúng những gì kho lưu trữ chứa (bản mã đối với bản sao lưu được mã hóa), bị xóa khi bước khôi phục kết thúc và, trên Linux và macOS nhưng không phải trên Windows, được tạo với quyền chỉ chủ sở hữu đọc được; trên Linux và macOS chúng không có tên trên đĩa trong khi đang mở, nên một tiến trình bị kill không để lại tệp nào.

### Truyền khóa qua biến môi trường, không qua dòng lệnh {#pass-the-keys-by-environment-variable-not-on-the-command-line}

Cả hai công cụ đều đọc `BACKUP_ENCRYPTION_KEY` và `BACKUP_MANIFEST_KEY`, và một bản sao lưu theo lịch nên dùng chúng.

Một cờ sẽ trở thành một phần dòng lệnh của tiến trình. Trong Kubernetes, điều đó có nghĩa là đặc tả CronJob chứa nguyên văn
KEK dạng base64 và khóa HMAC, nên bất kỳ ai có quyền `get`/`list` trên cronjob hoặc pod trong namespace đó đều đọc được cả hai
bằng `kubectl get cronjob -o yaml`, một tập chủ thể rộng hơn nhiều so với những ai nắm giữ Secret, và là quyền
thường được cấp cho dashboard chỉ đọc và service account của CI. Các giá trị đó cũng hiển thị trong
`/proc/<pid>/cmdline` với mọi tiến trình trên node, và trong bất kỳ lịch sử shell hay log CI nào đã ghép nên
lệnh. `--connection-string` đã có đường truyền qua biến môi trường chính vì lý do này; hai khóa bảo vệ
kho lưu trữ thì trước đây chưa có.

```yaml
env:
  - name: BACKUP_ENCRYPTION_KEY
    valueFrom: { secretKeyRef: { name: authagonal-backup, key: encryption-key } }
  - name: BACKUP_MANIFEST_KEY
    valueFrom: { secretKeyRef: { name: authagonal-backup, key: manifest-key } }
```

Nếu đặt cả hai thì cờ vẫn được ưu tiên, nên một lần khôi phục thủ công tương tác không cần thay đổi gì.

Hash xác lập rằng kho lưu trữ khớp với manifest, chứ không chứng minh cái nào là xác thực: manifest nằm trên cùng đích với dữ liệu, nên ai có thể viết lại `Clients.jsonl.gz` cũng có thể viết lại dòng ghi hash của nó. `--manifest-key` bịt lỗ hổng đó: bản sao lưu tính HMAC cho manifest, bước khôi phục kiểm tra nó, và khóa nằm ở nơi mà bên ghi bản sao lưu không với tới được. **Khôi phục đóng khi lỗi**: không có `--manifest-key` thì nó từ chối thay vì chỉ cảnh báo, và `--allow-unauthenticated-manifest` là lựa chọn tường minh để bỏ qua cho các kho lưu trữ được ghi trước khi có tính năng ký manifest.

Manifest ghi `TablePrefix`, `Source` và `RequestedTables`, và chữ ký của nó bao gồm các thuộc tính này. Phiên bản không biết các thuộc tính này không thể xác thực một manifest đã ký có chứa bất kỳ thuộc tính nào trong số đó: hãy nâng cấp những gì khôi phục hoặc hợp nhất bằng khóa manifest trước, hoặc cùng lúc với những gì sao lưu. Manifest do các phiên bản trước ký vẫn được xác minh.

### Sao lưu tăng dần {#incremental-backups}

Truyền `--incremental` để chỉ sao lưu các entity bị sửa đổi kể từ lần sao lưu thành công gần nhất. Công cụ dùng thuộc tính `Timestamp` dựng sẵn của Azure Table Storage để lọc và theo dõi watermark cao nhất trong một tệp `.lastbackup` ở thư mục đầu ra.

Nếu chưa có tệp `.lastbackup`, lần chạy tăng dần đầu tiên sẽ thực hiện sao lưu đầy đủ.

Mọi bộ lọc `Timestamp` tăng dần đều trừ đi một biên an toàn nhỏ (`BackupDefaults.WatermarkSkewMargin`, 5 phút) trước khi lọc. Watermark đến từ đồng hồ của bên gọi trong khi dấu thời gian của hàng do dịch vụ lưu trữ đóng, nên nếu không có biên này, một thay đổi được commit trong khoảng lệch đồng hồ sẽ bị lần chạy này và mọi lần chạy sau bỏ sót. Việc đọc lại phần biên chỉ tốn vài hàng trùng lặp mỗi lần chạy, và ngữ nghĩa upsert của bước khôi phục sẽ loại trùng.

### Bảng mặc định {#default-tables}

Công cụ sao lưu mặc định bao gồm mọi bảng của Authagonal (`BackupDefaults.Tables`):

`Users`, `UserEmails`, `UserFirstNames`, `UserLastNames`, `UserLogins`, `UserExternalIds`, `UserEmailDomains`, `UserEmailLocalPrefixes`, `UserOrganizations`, `Clients`, `Grants`, `GrantsBySubject`, `GrantsByExpiry`, `SigningKeys`, `SsoDomains`, `SamlProviders`, `OidcProviders`, `UpstreamRefreshTokens`, `UserProvisions`, `OwedCompensations`, `MfaCredentials`, `MfaChallenges`, `MfaWebAuthnIndex`, `ScimTokens`, `ScimGroups`, `ScimGroupExternalIds`, `ScimGroupRoleMappings`, `Roles`, `UserRoles`, `Scopes`, `BrandingSets`, `AgentProfiles`, `ProvisioningApps`, `Organizations`, `OrganizationSlugs`, `OrganizationMembers`, `UserMemberships`, `OrganizationEvents`

`OwedCompensations` chứa các lệnh xóa bù trừ mà một giao dịch [cấp phát](provisioning#compensating-deletes-and-owed-deletes) thất bại vẫn còn nợ một ứng dụng downstream.

`AgentProfiles`, `UserRoles` và `UpstreamRefreshTokens` được đưa vào tập này có chủ đích: thiếu chúng, một bản triển khai được khôi phục sẽ âm thầm yếu hơn bản đã được sao lưu (agent client mất giới hạn trần và các cổng chấp thuận, vai trò được định nghĩa nhưng không ai nắm giữ, refresh token phía trên biến mất).

Các bảng tạm thời (`SamlReplayCache`, `OidcStateStore`, `RevokedTokens`) mặc định bị loại trừ vì các mục trong đó bị giới hạn bởi thời gian sống của token; hãy đưa chúng vào một cách tường minh bằng `--tables` nếu cần. Bảng change-log `Tombstones` được engine sao lưu xử lý riêng và không nên được liệt kê.

### Khóa ký mặc định bị loại trừ {#signing-keys-are-excluded-by-default}

Bảng `SigningKeys` có trong danh sách bảng mặc định nhưng **mặc định bị lọc khỏi bản sao lưu** (`BackupOptions.IncludeSigningKeys`, mặc định `false`; CLI không bao giờ bật nó). Với các host dùng nguồn khóa cục bộ (lưu trong bảng), bảng này chứa **khóa riêng** dùng để ký JWT, và ghi nó vào một tệp sao lưu plaintext sẽ cho phép bất kỳ ai đọc được bản sao lưu giả mạo token. Điều này áp dụng cho **mọi** host: việc ký JWT không được ủy thác cho Vault Transit, nên không có cấu hình nào mà bảng `SigningKeys` không chứa khóa riêng.

> ⚠️ Chỉ chọn bật qua `BackupOptions.IncludeSigningKeys` khi bản thân đích sao lưu đã được mã hóa khi lưu trữ và được kiểm soát truy cập. Điều tương tự áp dụng cho phần còn lại của bản sao lưu: với secret provider **plaintext** mặc định, bản sao lưu cũng chứa client secret OIDC phía upstream và seed TOTP / MFA dưới dạng văn bản rõ. Xem [Cấu hình → Secret Provider](configuration#secret-provider).

### `--tables` chỉ định bảng thuộc tập sao lưu
{: id="--tables-names-tables-from-the-backup-set"}

Chỉ những bảng trong tập bảng đã khai báo (`BackupDefaults.Tables`, hoặc `KnownTables` bên dưới) mới được chỉ định. Một bảng nằm ngoài tập đó bị từ chối ngay từ đầu thay vì
tạo ra một kho lưu trữ mà bước khôi phục sẽ từ chối. Danh sách cho phép của bước khôi phục chính là tập đó, nên một kho lưu trữ chỉ định
bất kỳ thứ gì khác có thể được ghi, tính hash và ký, rồi không bao giờ khôi phục được. Các bảng tạm thời (mục token
bị thu hồi, bộ đếm giới hạn tốc độ) bị loại trừ có chủ đích: chúng tự hết hạn, và khôi phục các hàng cũ
chẳng đạt được gì.

## Khôi phục {#restore}

**Hãy tắt đăng ký khi khôi phục vào một triển khai đang hoạt động.** Chỉ mục email và hồ sơ người dùng được khôi phục từ các bảng riêng. Một người dùng mới có địa chỉ đang được lập chỉ mục tới một người dùng không có hồ sơ sẽ tiếp quản địa chỉ đó, nên một địa chỉ mà người dùng của nó chưa được khôi phục vẫn có thể được đăng ký. Chặn `POST /api/auth/register` ở phía trước máy chủ cho đến khi khôi phục xong, và tạm dừng những đường khác tạo người dùng (cấp phát SCIM, lần đăng nhập đầu tiên qua một nhà cung cấp danh tính, admin API).

```bash
dotnet run --project tools/Authagonal.Restore -- \
  --connection-string "DefaultEndpointsProtocol=https;..." \
  --input ./backups/20260329-120000
```

### Tùy chọn {#options-1}

| Tùy chọn | Mô tả |
|---|---|
| `--connection-string <conn>` | Connection string của Azure Table Storage (hoặc đặt biến môi trường `STORAGE_CONNECTION_STRING`) |
| `--input <dir>` | Thư mục sao lưu để khôi phục từ đó |
| `--mode <mode>` | Chế độ khôi phục: `upsert` (mặc định), `merge`, hoặc `clean` |
| `--tables <t1,t2,...>` | Danh sách bảng cần khôi phục, phân cách bằng dấu phẩy (mặc định: mọi tệp `.jsonl`/`.jsonl.gz` trong bản sao lưu) |
| `--prefix <prefix>` | Tiền tố tên bảng (cho lưu trữ đa tenant) |
| `--clean-env <env>` | Với `--mode clean`, chỉ xóa các hàng của môi trường này (tiền tố PartitionKey `<env>|`) |
| `--allow-clean-from-incremental` | Cho phép `--mode clean` với một bản sao lưu tăng dần |
| `--allow-clean-all-envs` | Cho phép `--mode clean` không kèm `--clean-env`, làm trống toàn bộ bảng |
| `--encryption-key <base64>` | Khóa mã hóa khóa dài 32 byte đã dùng khi ghi bản sao lưu. Bắt buộc với kho lưu trữ được mã hóa. Cũng đọc từ `BACKUP_ENCRYPTION_KEY`. |
| `--manifest-key <base64>` | Khóa HMAC đã dùng để ký bản sao lưu. **Bắt buộc** trừ khi có `--allow-unauthenticated-manifest`. Cũng đọc từ `BACKUP_MANIFEST_KEY`. |
| `--allow-unauthenticated-manifest` | Khôi phục mà không có `--manifest-key`, chấp nhận các hash chỉ phát hiện được hư hỏng chứ không phát hiện được giả mạo |
| `--allow-unencrypted` | Khi dùng với `--encryption-key`, chấp nhận một bản sao lưu không được mã hóa, hoặc tệp `_tombstones` văn bản thuần của một bản sao lưu mã hóa cũ được khôi phục mà không có `--manifest-key` (xem [Phát lại tombstone](#tombstone-replay)). Không bao giờ chấp nhận tệp dữ liệu văn bản thuần trong một bản sao lưu đã mã hóa |
| `--allow-unverified` | Khôi phục một bản sao lưu mà manifest hoàn toàn không có hash tệp nào |
| `--dry-run` | Hiển thị những gì sẽ được khôi phục và dọn sạch mà không ghi hay xóa |

### Chế độ khôi phục {#restore-modes}

| Chế độ | Hành vi |
|---|---|
| `upsert` | Chèn hoặc thay thế từng entity. Dữ liệu hiện có bị ghi đè. |
| `merge` | Chèn hoặc hợp nhất. Các thuộc tính hiện có không nằm trong bản sao lưu được giữ lại, trừ trên một hàng mà bản sao lưu ghi là đã bị xóa rồi tạo lại, hàng này được thay thế hoàn toàn: một cột chỉ có ở đích sẽ bị mất. |
| `clean` | Xóa mọi dữ liệu hiện có trong từng bảng mà bản sao lưu đã ghi nhận, rồi khôi phục. |

Các tệp sao lưu nén gzip (`.jsonl.gz`) được tự động phát hiện và giải nén; không cần thêm cờ nào.

Khôi phục cũng đưa phiên bản của [sự kiện tổ chức](organizations#organization-events) lùi lại cùng với phần dữ liệu còn lại, nên mọi consumer của các sự kiện đó phải bỏ các mốc phiên bản đã áp dụng và [đọc lại trạng thái hiện tại](organizations#applying-events-in-a-consumer) trước khi áp dụng thêm.

Khôi phục chế độ clean dọn sạch mọi bảng mà manifest liệt kê, kể cả bảng rỗng tại thời điểm sao lưu nên không có tệp dữ liệu, và mọi bảng mà bản sao lưu có tệp dữ liệu; `--tables` giới hạn những bảng nào. `SigningKeys` được để yên trừ khi đặt `RestoreOptions.IncludeSigningKeys`. Một bảng mà manifest không liệt kê và bản sao lưu không có tệp dữ liệu thì được để yên: bảng do một phiên bản mới hơn thêm vào, bảng bị loại khỏi bản sao lưu bằng `--tables`, hoặc bảng chưa tồn tại khi bản sao lưu được tạo. Một bảng được liệt kê nhưng nằm ngoài tập bảng của lần khôi phục này (`KnownTables`) và không có tệp dữ liệu cũng vậy, kèm một cảnh báo; bảng có tệp dữ liệu thì từ chối toàn bộ bước khôi phục, và `--tables` không gỡ bỏ điều đó. Khôi phục một bản tăng dần với `--allow-clean-from-incremental` chỉ dọn sạch những bảng mà nó có dữ liệu. Các bảng được dọn sạch được in ra (`RestoreResult.CleanedTables`), và với `--dry-run` chúng được in dưới dạng `Would clean` mà không có gì bị đụng tới.

### Phát lại tombstone {#tombstone-replay}

Bước khôi phục áp dụng tệp `_tombstones` của bản sao lưu, các thao tác xóa của mỗi bảng sau các hàng của nó: mỗi khóa được ghi lại sẽ bị xóa khỏi các bảng đã khôi phục (`RestoreOptions.ApplyTombstones`, mặc định `true`). Các thao tác xóa của một bản tăng dần cũng là một phần trạng thái của nó không kém các thao tác upsert; bỏ qua chúng sẽ làm sống lại các hàng đã xóa, kể cả những hàng đã bị xóa theo GDPR, khi khôi phục một chuỗi gồm bản đầy đủ cộng các bản tăng dần. Một khóa bị xóa rồi được tạo lại trước khi sao lưu nằm cả trong các tệp dữ liệu lẫn tệp tombstone; bước khôi phục giữ nó lại, theo cùng quy tắc dấu thời gian mà rollup áp dụng (xem [Rollup](#rollups)). Quy tắc này so sánh dấu thời gian của hàng như đã ghi trong các tệp dữ liệu của bản sao lưu đó, nên nó cần bảng của khóa nằm trong bản sao lưu. Hầu hết các store ghi log một thao tác xóa ngay trước khi thực hiện nó. Một hàng được cập nhật giữa hai thời điểm đó, và được bản sao lưu đọc trước khi bị xóa, có dấu thời gian muộn hơn thao tác xóa, nên nó được tính là đã tạo lại và được khôi phục dù nguồn không còn nó nữa. Khôi phục bản tăng dần kế tiếp thường sẽ loại bỏ nó. Có thể không khi store cũng ghi log các thao tác ghi của mình (xem [Sao lưu tăng dần dựa trên change-log](#change-log-driven-incrementals)), vì mục của lần cập nhật có thể thay thế mục của lần xóa trong change-log; và một rollup của chuỗi sẽ giữ hàng đó cho tới bản sao lưu đầy đủ kế tiếp. Bước khôi phục giữ các khóa đã xóa trong bộ nhớ khi chạy, khoảng 220 MB cho mỗi triệu khóa. Bản sao lưu đầy đủ không mang tệp tombstone. Khi khôi phục một bản đầy đủ theo sau là các bản tăng dần, hãy áp dụng chúng từ cũ nhất tới mới nhất để một lần tạo lại về sau được ghi sau một lần xóa trước đó. Hash của tệp tombstone được kiểm tra với manifest giống như các tệp dữ liệu, và trong một bản sao lưu được mã hóa thì nó được mã hóa như chúng.

Các phiên bản trước ghi tệp tombstone của một bản tăng dần đã mã hóa dưới dạng văn bản thuần. Tệp như vậy được chấp nhận khi khớp với hash trong manifest và manifest đã được xác thực (có cung cấp `ManifestKey` và MAC của nó được xác minh), và được báo bằng cảnh báo (`RestoreOptions.OnWarning`, `MergeService.OnWarning`, `RollupService.OnWarning`; ra lỗi chuẩn nếu không đặt). Không có manifest đã xác thực thì hash không chứng minh được gì, vì ai ghi được vào đích sao lưu đều có thể viết lại cả hai. Khi đó bước khôi phục từ chối trước khi thay đổi bất cứ thứ gì, trừ khi đặt `RestoreOptions.AllowUnencrypted` (`--allow-unencrypted`), trong trường hợp đó nó áp dụng tệp kèm cảnh báo. Tùy chọn này cũng chấp nhận một bản sao lưu hoàn toàn không mã hóa, nên chỉ đặt nó cho bản sao lưu mà bạn biết là bản cũ. `AllowUnencrypted` của thao tác hợp nhất hoặc rollup chỉ dành cho đầu vào hoàn toàn không mã hóa, không dành cho tệp này: hãy cung cấp khóa manifest, hoặc tạo bản sao lưu đầy đủ mới. Tệp dữ liệu trong một bản sao lưu đã mã hóa không bao giờ được chấp nhận dưới dạng văn bản thuần.

### Giữ nguyên chính xác kiểu dữ liệu {#exact-type-round-trip}

Các hàng được ghi với dấu định dạng `"@v"` mang chú thích kiểu EDM tường minh, nên bước khôi phục tái tạo đúng kiểu cột gốc (`Int64`, `Guid`, `Binary`, `DateTime`, `Double`); một chuỗi không có chú thích được khôi phục thành chuỗi. Các tệp sao lưu kiểu cũ không có dấu này sẽ quay về cách suy luận dựa trên hình dạng giá trị, chỉ được giữ lại để các bản sao lưu cũ vẫn khôi phục được (suy luận có thể gán sai kiểu cho các cột chuỗi trông giống GUID hoặc ngày tháng).

### Mã thoát {#exit-codes}

| Mã | Ý nghĩa |
|---|---|
| `0` | Thành công |
| `1` | Lỗi (thiếu tham số, đầu vào không hợp lệ) |
| `2` | Thành công một phần (một số entity gặp lỗi) |

### Host có bảng riêng: `KnownTables` {#a-host-with-its-own-tables-knowntables}

`BackupOptions.KnownTables` và `RestoreOptions.KnownTables` (đều là `string[]?`, null nghĩa là `BackupDefaults.Tables`) khai báo tập bảng mà một kho lưu trữ của bản triển khai của bạn được phép chỉ định một cách hợp lệ. Một host lưu dữ liệu riêng bên cạnh dữ liệu của Authagonal và sao lưu cả hai trong cùng một kho lưu trữ phải đặt giá trị này, nếu không mọi bản sao lưu chỉ định các bảng đó sẽ bị từ chối ngay từ đầu (`BackupService.cs:48`) và mọi lần khôi phục sẽ từ chối kho lưu trữ đó (`RestoreService.cs:17,167`).

- Host khai báo tập này từ trước. Nó không bao giờ được suy ra từ kho lưu trữ, và đó chính là mục đích: kho lưu trữ không được quyền chọn những bảng mà bước khôi phục sẽ ghi.
- Truyền **cùng một** tập cho cả hai tùy chọn. Một bản sao lưu được tạo với tập rộng hơn chỉ khôi phục được qua một lần khôi phục khai báo cùng tập đó.

### Khôi phục một bản đầy đủ và các bản tăng dần của nó {#restoring-a-full-backup-and-its-incrementals}

Mỗi lần chạy khôi phục nhận một bản sao lưu. Thứ tự của các lần chạy riêng rẽ do bạn chịu trách nhiệm: bản đầy đủ trước, sau đó là mọi bản tăng dần sau nó, cũ nhất trước. Bước khôi phục không thể biết một lần chạy đã bị bỏ qua, bị lặp lại hay sai thứ tự, và không gì có thể biết bản tăng dần cuối cùng bị thiếu. Để chuỗi được kiểm tra, hãy hợp nhất nó trước rồi khôi phục bản đã hợp nhất (xem [Bước hợp nhất kiểm tra những gì](#what-a-merge-checks)). Tuy vậy, bước khôi phục có cảnh báo (`RestoreOptions.OnWarning`; ra lỗi chuẩn nếu không đặt) khi manifest ghi một id khác với id đã dùng để đọc nó, như với một thư mục sao lưu được sao chép hoặc đổi tên, và không vì thế mà từ chối bản đó. Công cụ khôi phục lấy id từ phần cuối của `--input`, nên một liên kết như `latest`, hoặc một volume được gắn dưới tên khác, sẽ gây ra cảnh báo này dù bản sao lưu hoàn toàn tốt.

## Dùng thư viện {#using-the-library}

Gói NuGet `Authagonal.Backup` cung cấp các thao tác tương tự để dùng bằng code, cho các background service hoặc điều phối tùy chỉnh:

| Kiểu | Mục đích |
|---|---|
| `BackupService` | Chạy sao lưu đầy đủ hoặc tăng dần với một `TableServiceClient`, ghi vào một `IBackupTarget` |
| `RestoreService` | Kiểm tra hash và ghi một bản sao lưu trở lại Table Storage |
| `MergeService` | Đọc tuần tự một bản sao lưu đầy đủ cộng các bản tăng dần (và tombstone của chúng) thành một khung nhìn trạng thái hiện tại |
| `RollupService` | Gộp các bản tăng dần thành một bản sao lưu đầy đủ mới, có thể xóa các bản đầu vào |
| `BackupOptions` / `RestoreOptions` | Cấu hình cho từng lần chạy |
| `BackupDefaults` | Danh sách bảng mặc định và các preset change-log |
| `IBackupSource` / `IBackupTarget` | Lớp trừu tượng lưu trữ; `FileSystemBackupSource` / `FileSystemBackupTarget` là các hiện thực dựng sẵn. Hiện thực `IBackupTarget` để ghi vào blob storage hoặc nơi khác. |

```csharp
var serviceClient = new TableServiceClient(connectionString);
var target = new FileSystemBackupTarget("./backups");
var options = new BackupOptions { Incremental = true, Gzip = true };
var manifest = await new BackupService(serviceClient, target, options).RunAsync(ct);
```

### Sao lưu tăng dần dựa trên change-log {#change-log-driven-incrementals}

Azure Table Storage chỉ đánh chỉ mục `PartitionKey` và `RowKey`, nên một bản sao lưu tăng dần lọc theo `Timestamp` vẫn là một lượt quét toàn bộ từng bảng. Để tránh điều đó, các store của Authagonal ghi lại mọi thay đổi vào một change-log qua điểm mở rộng `IChangeWriter` (`Authagonal.Core`), được hiện thực cho Azure bởi `TableChangeWriter` (`Authagonal.AzureProvider`). Đó là một bảng vật lý duy nhất, vẫn mang tên `Tombstones`: PK = tên bảng logic, RK = `"{pk}|{rk}"`, một cột `Op` có giá trị `"U"` (upsert) hoặc `"D"` (xóa), cùng các cột `OrigPK`/`OrigRK` có thẩm quyền (một ký tự `|` bên trong PartitionKey gốc khiến việc tách RowKey ghép trở nên mơ hồ, nên bên đọc bản sao lưu tin vào các cột này và chỉ quay về cách tách chuỗi với các hàng kiểu cũ). Mỗi khóa giữ một hàng (upsert-replace), nên thao tác cuối cùng trong một cửa sổ sao lưu là thao tác được giữ lại.

Khi bật đường change-log, một bản sao lưu tăng dần liệt kê các mục change-log `Op = "U"` của một bảng kể từ watermark và đọc điểm từng hàng đang tồn tại thay vì quét bảng. Tính năng này **phải chủ động bật và mặc định tắt**: `BackupOptions.ChangeLoggedTables` null hoặc rỗng nghĩa là mọi bảng vẫn đi theo đường quét, nên cơ chế này được phát hành ở trạng thái chưa hoạt động cho tới khi có một lần bật có chủ đích (một lần triển khai không thể âm thầm bỏ sót các hàng bị thay đổi bởi code từ trước khi có cơ chế ghi nhận). Hai preset:

| Preset | Nội dung |
|---|---|
| `BackupDefaults.ChangeLoggedTables` | Các bảng có mọi thao tác ghi đều được change-log ghi nhận đầy đủ: `UserEmails`, `UserFirstNames`, `UserLastNames`, `UserLogins`, `UserExternalIds`, `UserEmailDomains`, `UserEmailLocalPrefixes`, `UserOrganizations`, `ScimGroupRoleMappings`, `ProvisioningApps`, `OwedCompensations`, `Organizations`, `OrganizationSlugs`, `OrganizationMembers`, `UserMemberships` |
| `BackupDefaults.ChangeLoggedTablesWithUsers` | Cùng tập đó cộng thêm `Users`. Các thao tác ghi trạng thái đăng nhập của Users cố ý không được ghi nhận (đường nóng, giá trị thấp), nên preset này **chỉ an toàn khi bạn cũng chạy lượt quét toàn bộ làm lưới an toàn bên dưới** |

Thuộc tính `ChangeLogTables` của manifest liệt kê những bảng mà một lần chạy đã đọc qua change-log; null hoặc rỗng nghĩa là lần chạy có độ phủ quét toàn bộ (một bản sao lưu đầy đủ, một bản tăng dần quét thông thường, hoặc một lượt quét lưới an toàn).

### Lượt quét toàn bộ làm lưới an toàn {#full-scan-backstop}

Vì việc ghi nhận qua change-log có thể bỏ sót thao tác ghi (các trường trạng thái đăng nhập, bên ghi không đi qua store, các pod chạy code từ trước khi có cơ chế ghi nhận trong lúc triển khai), hãy kết hợp các bản tăng dần dựa trên change-log với một lượt quét lại toàn bộ định kỳ. Đặt `BackupOptions.WatermarkOverride` thành dấu thời gian của lượt quét có độ phủ toàn bộ gần nhất và để trống `ChangeLoggedTables` cho lần chạy đó: khi đó bản tăng dần lọc theo `Timestamp` trên toàn bộ khoảng thời gian kể từ lượt quét đó, thu lại mọi thứ mà change-log chưa từng ghi nhận. Một lượt lưới an toàn hằng ngày song song với các bản tăng dần dựa trên change-log hằng giờ là nhịp độ hợp lý. Xóa là loại thay đổi duy nhất không tự phục hồi được (một lượt quét hàng đang tồn tại không thể thấy một hàng đã biến mất), và đó là lý do các store ghi tombstone xóa **trước** khi xóa hàng dữ liệu.

**Một lượt lưới an toàn không thay thế các bản tăng dần được tạo trước nó.** Khi change-log đã được dọn, đừng bỏ bản nào trong số đó ra khỏi chuỗi, dù xét về thao tác xóa hay trạng thái đăng nhập. Lượt lưới an toàn đọc các hàng đang tồn tại khi nó chạy, nên trong các lần xóa trước đó nó chỉ giữ những lần mà mục change-log vẫn còn, và trong trạng thái đăng nhập trước đó chỉ giữ phần được ghi kể từ `Watermark` của nó. Khi lượt lưới an toàn lùi đủ xa, việc hợp nhất chấp nhận nó mà không cần bản tăng dần đứng trước, và một hàng đã xóa trước khi dọn sẽ xuất hiện trở lại.

Mọi bộ lọc tăng dần, kể cả lưới an toàn, đều trừ `BackupDefaults.WatermarkSkewMargin` (5 phút) khỏi watermark; bên gọi nào dọn change-log sau một lần sao lưu phải giới hạn việc dọn theo cùng biên đó, nếu không họ sẽ xóa các hàng mà lần chạy kế tiếp vẫn cần.

### Rollup {#rollups}

`RollupService.RollupAsync` hợp nhất một bản sao lưu đầy đủ và các bản tăng dần của nó thành một bản sao lưu đầy đủ mới; `RollupAndCleanAsync` còn xóa các bản đầu vào sau đó. Tham số tùy chọn `newBackupId` đặt tên cho kết quả (null thì suy ra một id dạng dấu thời gian); một snapshot được giữ lại đặc biệt (ví dụ rollup hằng tuần) phải truyền id của nó ở đây, vì cơ chế lưu giữ theo id liệt kê các backup id vật lý, không phải manifest.

Một rollup nhận một backup id không có manifest và không có tệp nào, dù là bản đầy đủ hay tăng dần, sẽ bị từ chối là không tìm thấy trước khi có gì được ghi hoặc xóa. Rollup nhận một bản tăng dần làm bản đầy đủ của nó cũng bị từ chối theo cùng cách.

Rollup từ chối một tệp mà manifest của nó không liệt kê, giống như bước khôi phục, trước khi ghi bất cứ thứ gì. Điều này áp dụng cho một tệp dữ liệu khi manifest ghi hash tệp, ghi một bản sao lưu không ghi nhận được gì, hoặc đã được xác minh với một `manifestKey`, và cho một tệp `_tombstones` chỉ khi có `manifestKey`: các bản tăng dần cũ hơn không ghi hash cho nó. Tệp dữ liệu là thứ mà bước khôi phục coi là tệp dữ liệu, tức mọi tệp không bắt đầu bằng `_` và có tên đứng trước phần mở rộng, nên một `README.md` hay `Users.jsonl.bak` lạc vào sẽ bị từ chối. Một bản sao lưu không có hash và không có `manifestKey` có thể chứa tệp dữ liệu không được liệt kê, nhưng mỗi tệp phải được đặt tên `{table}.jsonl` hoặc `{table}.jsonl.gz` cho một bảng của tập sao lưu hoặc của một manifest nguồn. Khi một bảng có cả hai, rollup chỉ đọc `.jsonl.gz`.

Trong khi hợp nhất, và khi khôi phục một bản tăng dần, tombstone được áp dụng theo thứ tự thời gian: một thao tác xóa chỉ loại bỏ một hàng đã ghi nhận khi `Timestamp` của hàng không muộn hơn `DeletedAt` của tombstone (dấu thời gian bằng nhau thì xóa). Một khóa bị xóa sớm trong cửa sổ và được tạo lại sau đó có cả một tombstone lẫn một bản ghi nhận đang tồn tại, và hàng được tạo lại sẽ tồn tại qua bước rollup. Các tombstone kiểu cũ không có `DeletedAt` sẽ xóa vô điều kiện.

### Bước hợp nhất kiểm tra những gì {#what-a-merge-checks}

`MergeService` và `RollupService` nhận một bản đầy đủ rồi đến các bản tăng dần của nó. Trước khi ghi bất cứ thứ gì, chúng kiểm tra các manifest:

- mỗi đầu vào đều có manifest ghi đúng id mà nó được đọc theo, và không id nào xuất hiện hai lần;
- đầu vào đầu tiên là một bản đầy đủ và mọi đầu vào sau đó là bản tăng dần;
- mọi đầu vào đều được tạo với cùng một tiền tố tên bảng, khi manifest có ghi tiền tố đó. Các bản lưu trữ do phiên bản trước tạo ra không ghi: với chúng, bước hợp nhất sẽ cảnh báo khi các bản tăng dần ghi những bản đầy đủ khác nhau trong `ParentBackupId`;
- mọi đầu vào đều được đọc từ cùng một tài khoản lưu trữ, qua cùng một địa chỉ, khi manifest có ghi điều đó (`Source`, một giá trị băm của điểm cuối tài khoản và tiền tố tên bảng; bản đã hợp nhất mang giá trị của bản đầy đủ). Lược đồ, cổng mặc định, chữ hoa chữ thường và token SAS không tạo ra khác biệt. Tài khoản đã được chuyển đi, hoặc nay được truy cập qua địa chỉ khác, cần một bản đầy đủ mới;
- mỗi bản tăng dần bao gồm mọi bảng mà bản đầy đủ liệt kê, và mọi bảng mà một bản tăng dần đứng trước nó có chứa hàng. Một bản được tạo với `Tables` hẹp hơn không cho biết gì về thay đổi ở các bảng còn lại. Một bảng đã bị xóa khỏi kho lưu trữ kể từ đó cũng thiếu theo cách tương tự, vì một lượt chạy bỏ qua bảng không tồn tại: hãy tạo bản sao lưu đầy đủ mới. Bảng được theo dõi bằng change-log (xem [Sao lưu tăng dần dựa trên change-log](#change-log-driven-incrementals)) thì khác: bản tăng dần vẫn liệt kê bảng đã bị xóa, với không hàng nào, và không bị từ chối. Bảng bị xóa rồi tạo lại giữa hai lần sao lưu cũng không bị từ chối. Trong cả hai trường hợp, các hàng cũ vẫn còn trong kết quả hợp nhất: hãy tạo bản đầy đủ mới;
- không bản tăng dần nào được yêu cầu đọc một bảng mà bản đầy đủ không được yêu cầu đọc, hoặc không được yêu cầu đọc một bảng mà bản đầy đủ được yêu cầu. Một lượt chạy ghi lại danh sách nó nhận được trong `RequestedTables`, dù từng bảng có tồn tại hay không, với `SigningKeys` chỉ khi `IncludeSigningKeys` được bật. Bản đầy đủ không có gì của một bảng nó không được yêu cầu đọc, nên các hàng đã có trước khi các thay đổi của bản tăng dần bắt đầu sẽ bị bỏ sót. Bản tăng dần được yêu cầu ít bảng hơn cũng bị từ chối, vì nó có thể thế chỗ một bản tăng dần bị thiếu của chuỗi này. Điều đó không khiến nó thuộc một chuỗi khác: `IncludeSigningKeys` không thuộc phạm vi của `Watermark`, nên sau khi tắt nó, bản tăng dần kế tiếp vẫn nối tiếp cùng `Watermark` đó. Hãy tạo bản sao lưu đầy đủ mới, và chỉ bỏ bản tăng dần như vậy khỏi danh sách nếu nó thuộc một chuỗi có bản đầy đủ riêng. Nếu không, bản tăng dần kế tiếp bắt đầu từ `Watermark` của nó: nếu bản kế tiếp có trong danh sách, việc hợp nhất từ chối bản đó vì khoảng trống, còn nếu không có bản nào, không gì trong các manifest cho thấy thay đổi bị thiếu. Các lịch chỉ khác nhau ở `IncludeSigningKeys` dùng chung một `Watermark`, nên hãy để chúng trong các thư mục riêng. Bảng được yêu cầu cho cả hai và được tạo sau bản đầy đủ thì được chấp nhận;
- không đầu vào nào liệt kê một bảng mà đầu vào đứng trước có dưới dạng chữ hoa chữ thường khác (`users` sau `Users`): bước hợp nhất sẽ coi chúng là hai bảng, và một lệnh xóa được ghi dưới tên này có thể không tới được các hàng được giữ dưới tên kia. Hãy tạo một bản đầy đủ mới, và giữ nguyên cách viết trong `--tables` ở mọi lần chạy;
- các bản tăng dần được liệt kê cũ nhất trước, theo `BackupTimestamp`;
- mọi bản tăng dần đều ghi một `Watermark`, tức là các thay đổi của nó lùi về đến đâu, và không thiếu gì ở giữa: nó không muộn hơn `BackupTimestamp` của bản đứng trước (sớm hơn là bình thường, như với lượt lưới an toàn);
- bản tăng dần đầu tiên không được tạo trước dữ liệu mà bản đầy đủ đang giữ, và không để lại khoảng trống sau đó.

`ParentBackupId` khác nhau không bị từ chối, vì rollup không làm thay đổi giá trị mà các bản tăng dần về sau ghi, và một bản tăng dần bắt đầu trong khi một bản đầy đủ đang chạy sẽ ghi bản đầy đủ trước đó. Bản sao lưu do phiên bản trước tạo ra không ghi `Source` và không được so sánh, nên một chuỗi gồm các bản như vậy không được phân biệt với chuỗi có cùng tiền tố được tạo từ một tài khoản lưu trữ khác: hãy giữ chúng ở các kho riêng, với khóa manifest riêng. Không thể phát hiện việc thiếu bản tăng dần cuối cùng.

Các bước kiểm tra thứ tự và khoảng trống so sánh khoảng thời gian mà mỗi bản sao lưu bao phủ, không so sánh những gì nó đã đọc. Khi hai lượt chạy chồng lên nhau, hoặc một lượt chạy thất bại sau khi đã ghi manifest, hai bản sao lưu có thể bao phủ cùng một khoảng thời gian, và việc mất một trong hai bản có thể không được nhận ra. Nếu bản bị mất là lượt quét toàn bộ duy nhất của `Users` cho khoảng đó còn bản kia đọc `Users` từ change-log, thì trạng thái đăng nhập được ghi khi ấy, thứ mà lượt chạy theo change-log không chứa (xem [Lượt quét toàn bộ làm lưới an toàn](#full-scan-backstop)), sẽ bị thiếu mà không có cảnh báo. Đừng để các lượt chạy của cùng một chuỗi chồng lên nhau, và cho mỗi lịch một thư mục hoặc tiền tố bảng riêng.

Khi bản đầy đủ có ghi `RequestedTables`, bản tăng dần tạo sau khi tập bảng thay đổi không thể được hợp nhất lên nó: sau một lần nâng cấp thêm bảng vào tập mặc định, sau khi thêm hoặc bớt một bảng trong `Tables`, hoặc sau khi bật hay tắt `IncludeSigningKeys`. Hãy tạo bản sao lưu đầy đủ mới. Với đích là hệ thống tệp, một danh sách `Tables` chưa từng chạy ở đó thường tự bắt đầu một bản đầy đủ mới, vì `Watermark` được lưu theo từng tiền tố bảng và danh sách. Điều này không đúng khi thư mục có một `.lastbackup` không phạm vi, do các lượt chạy không có tiền tố bảng lẫn danh sách ghi ra: lượt chạy chưa có `Watermark` riêng sẽ dùng tệp đó, dù host có tiền tố bảng hay không, và tạo một bản tăng dần. Bản tăng dần có ít bảng hơn bản đầy đủ của nó thì sinh ra khi tắt `IncludeSigningKeys`, khi đặt danh sách `Tables` cho một host vốn đang chạy tập mặc định mà cơ chế dùng tệp đó được áp dụng, khi một bảng bị loại khỏi tập mặc định, khi đích bỏ qua phạm vi của `Watermark`, hoặc do `WatermarkOverride`. Bản đầy đủ do phiên bản cũ tạo không ghi danh sách nào: hợp nhất lên nó, bản tăng dần có nhiều bảng hơn được hợp nhất kèm cảnh báo, còn bản thiếu một bảng mà bản đầy đủ liệt kê vẫn bị từ chối. `BackupService` cảnh báo qua `OnWarning` khi một bản tăng dần đọc một bảng mà bản đầy đủ nó đi theo không được yêu cầu đọc, hoặc không đọc một bảng mà bản đầy đủ đó đã được yêu cầu đọc (hoặc, nếu bản đầy đủ không ghi danh sách, một bảng mà nó chứa), để có thể tạo bản sao lưu đầy đủ mới trước khi việc hợp nhất từ chối hai bản này. Nó làm việc đó nếu đọc được manifest của bản đầy đủ: qua `ChainSource`, hoặc qua đích nếu đích cũng là một nguồn. Công cụ sao lưu làm việc này. Khi một lần rollup đã xóa bản đầy đủ đó, nó chỉ cảnh báo nếu không có bản đầy đủ nào ở đó phù hợp, tính các bản cùng tiền tố bảng và cùng tài khoản lưu trữ, và các bản không ghi cả hai, đúng như phiên bản cũ đã ghi. Cảnh báo chỉ nêu tên một bản đầy đủ khi bản đó ghi đúng tiền tố bảng và tài khoản lưu trữ của chính lần chạy. Một thư mục có thể chứa bản sao lưu của các host khác, nên với mọi bản đầy đủ khác, nó không nêu tên và cho biết lý do. Bản đầy đủ có danh sách phù hợp nếu nó được yêu cầu đọc đúng các bảng đó. Bản không có danh sách phù hợp nếu nó không chứa gì mà bản tăng dần không đọc và dữ liệu của nó không kết thúc trước thời điểm bản cha được tạo. Một bản như vậy có thể thuộc chuỗi khác do phiên bản cũ để lại, và khi đó không có cảnh báo nào dù việc hợp nhất sẽ từ chối bản tăng dần cùng bản đầy đủ của chính nó.

Bản sao lưu đã hợp nhất hoặc rollup ghi lại `RequestedTables` của bản đầy đủ, không phải những gì được yêu cầu cho các bản tăng dần. Bản sao lưu do phiên bản cũ tạo không ghi danh sách nào, và chuỗi có bất kỳ đầu vào nào thiếu nó sẽ được hợp nhất kèm cảnh báo. Khi bản đầy đủ có ghi, mọi bản tăng dần vẫn được kiểm tra xem có thừa bảng không, theo danh sách của chính nó hoặc theo các bảng nó liệt kê, và chỉ kiểm tra thiếu bảng khi nó có ghi danh sách. Khi bản đầy đủ không ghi, không có gì bị từ chối vì lý do này, vì một bảng nó không liệt kê có thể đơn giản là chưa tồn tại. Những gì việc hợp nhất hoặc rollup đã cảnh báo không được ghi lại trong kết quả: một rollup đã cảnh báo lúc được tạo sẽ không nói gì khi sau đó được hợp nhất hoặc khôi phục một mình, vì vậy hãy đọc cảnh báo của nó ngay lúc đó.

`Watermark` chỉ chắc chắn đối với các bảng mà bản đầy đủ liệt kê. Với một bảng xuất hiện lần đầu sau bản đầy đủ, một bản tăng dần không được yêu cầu đọc bảng đó có thể thế chỗ một bản bị thiếu đã được yêu cầu đọc; việc so sánh các bảng được yêu cầu chỉ ngăn được điều này khi cả bản đầy đủ lẫn bản tăng dần đều ghi danh sách.

Có hai loại đầu vào bị từ chối và có thể bỏ ra khỏi danh sách. Một bản sao lưu không có manifest là bản chưa hoàn tất: manifest được ghi sau cùng, và watermark chỉ dịch chuyển sau đó, nên bản tăng dần tiếp theo bao phủ cùng cửa sổ ấy. Một host lập danh sách từ các id có trong kho phải bỏ qua những bản này, nếu không mọi lần rollup về sau đều bị từ chối. Và một bản tăng dần bắt đầu ngay trước bản đầy đủ mà nó được liệt kê phía sau: bản đầy đủ và bản tăng dần kế tiếp chứa mọi thứ mà nó chứa. Id chính xác đến giây và xếp bản đầy đủ lên trước, nên điều này xảy ra khi cả hai được lên lịch vào cùng một thời điểm. Điều này không đúng với một rollup: một bản tăng dần bị từ chối vì cũ hơn dữ liệu của rollup có thể chứa những thay đổi mà rollup đó thiếu.

Một bản đầy đủ được tạo giữa hai bản tăng dần sẽ dời watermark, nên chuỗi không thể đi qua nó: những gì thay đổi giữa bản tăng dần cuối cùng trước bản đầy đủ đó và chính bản đầy đủ đó không nằm trong bản tăng dần nào. Hãy bắt đầu lần hợp nhất tiếp theo từ bản đầy đủ mới hơn.

Một bản sao lưu đã hợp nhất hoặc đã rollup ghi vào `Watermark` điểm kết thúc của dữ liệu. Các rollup do phiên bản trước tạo ra không ghi điều đó: một rollup như vậy được coi là chứa dữ liệu đến thời điểm nó được ghi, nên bản tăng dần tạo trước thời điểm đó bị từ chối, và một bản bị thiếu giữa đầu vào cuối cùng của rollup và thời điểm đó sẽ không được phát hiện.

Với chuỗi bạn đã tự kiểm tra, `AllowUncheckedChain` (có trên cả hai dịch vụ, mặc định tắt) chỉ giữ lại kiểm tra đầu tiên trong số này và việc từ chối một bản tăng dần được truyền vào làm bản đầy đủ, đồng thời báo mỗi lần sử dụng qua `OnWarning`. Tùy chọn này bỏ qua các kiểm tra về chế độ của đầu vào, tiền tố tên bảng, `Source`, các bảng được bao phủ và được yêu cầu, chữ hoa chữ thường của tên bảng, thứ tự và khoảng trống. Nó không bỏ việc từ chối đầu vào không được mã hóa.

Các kiểm tra chỉ tốt như chính các manifest. Hãy truyền khóa manifest (`manifestKey`; `MergeToCallbackAsync` có một overload nhận khóa này) để mỗi manifest được xác thực trước; không có khóa thì manifest được chấp nhận đúng như khi đọc được.

Khi có `encryptionKey`, mọi đầu vào đều phải được mã hóa. Đầu vào có manifest không ghi khóa nội dung sẽ bị từ chối trước khi ghi hay xóa bất cứ thứ gì, giống như khi khôi phục. Với các kho lưu trữ cũ hơn tính năng mã hóa bản sao lưu, hãy đặt `AllowUnencrypted` (có trên cả hai dịch vụ, mặc định tắt): mỗi đầu vào như vậy được báo qua `OnWarning`, và những gì được ghi ra đều được mã hóa. Rollup có đầu vào từ trước khi bật mã hóa cần đến thiết lập này.

Hợp nhất hoặc rollup không ghi đè lên đầu vào của chính nó: một id đầu ra trùng với id của một đầu vào, không phân biệt chữ hoa chữ thường, bị từ chối trước khi ghi bất cứ thứ gì, dù được truyền qua `newBackupId` hay suy ra từ thời gian (`RollupService` chờ sang giây kế tiếp thay vì suy ra id của một đầu vào). Một bản sao lưu đã có sẵn dưới id đầu ra mà không phải đầu vào thì vẫn bị ghi đè: các tệp cùng tên được thay thế, còn mọi tệp khác vẫn nằm nguyên tại chỗ, không được liệt kê trong manifest mới.

`RollupAndCleanAsync` chỉ xóa các đầu vào sau khi đã đọc lại bản sao lưu mới và đối chiếu với manifest của nó: hash của các tệp, không có tệp dữ liệu hay tệp tombstone nào không được liệt kê, và MAC khi có khóa manifest. Nó đọc qua nguồn; nếu đích là một kho khác, hãy đặt `RollupService.VerifySource` thành một nguồn trỏ tới kho đó.

## Docker {#docker}

Công cụ sao lưu có sẵn một Dockerfile (`tools/Authagonal.Backup/Dockerfile`) để chạy trong CI hoặc không cần cài .NET SDK:

```bash
docker build -f tools/Authagonal.Backup/Dockerfile -t authagonal-backup .

docker run --rm -v $(pwd)/backups:/backups \
  -e STORAGE_CONNECTION_STRING="..." \
  authagonal-backup --output /backups
```

Công cụ khôi phục không có image; hãy chạy nó bằng .NET SDK (`dotnet run --project tools/Authagonal.Restore`).

## Lên lịch sao lưu {#scheduling-backups}

Để dùng trong production, hãy chạy công cụ sao lưu theo lịch (ví dụ bản đầy đủ hằng ngày + bản tăng dần hằng giờ):

```bash
# Daily full backup (compressed)
0 2 * * * authagonal-backup --connection-string "$CONN" --output /backups --gzip

# Hourly incremental (compressed), at half past so that it never starts with the full
30 * * * * authagonal-backup --connection-string "$CONN" --output /backups --incremental --gzip
```

Các host nhúng thư viện thường chạy bản tăng dần hằng giờ với đường change-log được bật, một lượt quét toàn bộ làm lưới an toàn hằng ngày, và các lần rollup định kỳ để giới hạn độ dài chuỗi tăng dần.

Để biết thiết kế đằng sau các bản sao lưu này, xem [Sao lưu Azure Table Storage: Một cách tiếp cận thực tiễn](whitepaper-table-storage-backup).
