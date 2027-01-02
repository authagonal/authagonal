---
layout: default
title: Cấp phát
locale: vi
---

# Cấp phát TCC

Authagonal cấp phát người dùng vào các ứng dụng downstream theo mẫu **Try-Confirm-Cancel (TCC)**. Điều này bảo đảm mọi ứng dụng đều đồng thuận trước khi người dùng có quyền truy cập, với khả năng quay lui sạch sẽ nếu có ứng dụng nào từ chối.

## Khi nào việc cấp phát chạy {#when-provisioning-runs}

Việc cấp phát chạy tự động mỗi khi người dùng được tạo, bất kể theo đường tạo nào, trừ việc người dùng được mời không được cấp phát lúc mời mà ở lần authorize đầu tiên qua một client có `ProvisioningApps`:

| Endpoint | Điều kiện kích hoạt |
|---|---|
| `POST /api/v1/profile/` | Quản trị viên tạo người dùng |
| `POST /api/auth/register` | Tự đăng ký |
| SAML ACS (`POST /saml/{id}/acs`) | Lần đăng nhập SSO đầu tiên (người dùng mới) |
| Callback OIDC (`GET /oidc/callback`) | Lần đăng nhập SSO đầu tiên (người dùng mới) |
| SCIM (`POST /scim/v2/Users`) | Cấp phát từ identity provider |
| `GET /connect/authorize` | Lần authorize đầu tiên qua một client có `ProvisioningApps` |

Các tổ hợp ứng dụng/người dùng đã được cấp phát sẽ được bỏ qua (theo dõi trong bảng `UserProvisions`). Một lần [kết nạp vào tổ chức](#organization-admission) qua SCIM sẽ hỏi lại mọi ứng dụng, còn một `POST` theo phạm vi tổ chức với `active: false` tạo tài khoản mà không hỏi ứng dụng nào.

Các đường tạo người dùng cấp phát vào **mọi ứng dụng đã cấu hình**. Authorize endpoint chỉ cấp phát vào danh sách `ProvisioningApps` của client.

**Khi bị từ chối:** Nếu bất kỳ ứng dụng cấp phát nào từ chối người dùng ở pha Try, một callback thất bại, hoặc giao dịch thất bại sau các lần confirm, mọi ứng dụng có thể đang giữ thứ gì đó cho người dùng sẽ bị cancel hoặc bù trừ (xem [Thất bại và bù trừ](#failure-and-compensation)), và người dùng vừa được tạo sẽ bị quay lui bằng một cơ chế quay lui duy nhất mà các đường tạo người dùng dùng chung (xem [Quay lui người dùng vừa tạo](#rollback-of-a-created-user)). Người dùng hoặc có mặt trong Authagonal và trong mọi ứng dụng đã được cấp phát, hoặc không có mặt ở đâu cả. Điều này ngăn tình trạng người dùng chỉ được tạo một nửa. Những gì bên gọi nhận được tùy thuộc vào đường đi:

| Đường đi | Response |
|---|---|
| Quản trị viên tạo (`POST /api/v1/profile/`), tự đăng ký | `422 Unprocessable Entity` kèm lý do từ chối |
| SAML ACS, callback OIDC | `400 Bad Request`, `{ "error": "provisioning_rejected", "message": "..." }` |
| Tạo qua SCIM, theo phạm vi client | SCIM `400`, `scimType: invalidValue`, với một thông báo cố định (văn bản của ứng dụng downstream không được phản hồi lại cho identity provider) |
| SCIM, theo phạm vi tổ chức | Xem [Kết nạp vào tổ chức](#organization-admission) |
| Xác nhận việc nhận lại tài khoản không mật khẩu | `400 provisioning_rejected` dạng JSON, hoặc chuyển hướng tới `/login?error=provisioning_rejected&error_description=...` khi người dùng bấm trên trình duyệt (xem [Nâng cấp người dùng](user-upgrade)) |
| `GET /connect/authorize` | Chuyển hướng trở lại client với `error=access_denied` |

Request tạo của quản trị viên chấp nhận `skipProvisioning: true`, dành cho bên gọi bên thứ nhất mà chính nó là đích cấp phát và không muốn callback của mình bị gọi lại trong lúc đang thiết lập người dùng dở dang. Khi đó không có gì được cấp phát và không ứng dụng nào được gọi cho người dùng đó.

## Cấu hình {#configuration}

### 1. Định nghĩa các ứng dụng cấp phát
{: id="1-define-provisioning-apps"}

Trong `appsettings.json`:

```json
{
  "ProvisioningApps": {
    "my-backend": {
      "CallbackUrl": "https://api.example.com/provisioning",
      "ApiKey": "secret-bearer-token",
      "TryTimeoutSeconds": 60
    }
  }
}
```

`TryTimeoutSeconds` là tùy chọn (mặc định 60). Giá trị này áp dụng trọn vẹn cho Try khi SCIM thêm ai đó vào một tổ chức hoặc cho họ trở lại, và cho `/groups/try`; mọi Try khác (đăng ký, đăng nhập, quản trị viên tạo) bị bỏ sau tối đa 10 giây, bất kể giá trị là bao nhiêu. Hãy tăng nó khi ứng dụng downstream thực hiện công việc thực sự trong hai lệnh gọi đó. Confirm, Cancel và Deprovision luôn dùng một thời gian chờ cố định ngắn (10 giây) và không điều chỉnh được; chúng lúc nào cũng nên nhẹ. Giá trị bằng 0 hoặc nhỏ hơn đặt trong cấu hình sẽ khiến host không khởi động được, kèm thông báo nêu tên thiết lập.

Mục cấu hình `ProvisioningApps` chỉ được đọc khi không có `IProvisioningAppStore` nào được đăng ký. Các provider Azure Table, AWS và SQL đều đăng ký một store như vậy, và khi đó thư viện phân giải ứng dụng từ store (xem [Tùy biến cách phân giải ứng dụng](#custom-app-resolution)), nên với một provider lưu trữ bền vững, hãy định nghĩa ứng dụng qua admin API thay vì trong `appsettings.json`.

`ReceiveGroups` là tùy chọn (mặc định `false`): ứng dụng cũng nhận [callback nhóm](#group-callbacks).

### 2. Gán ứng dụng cho client
{: id="2-assign-apps-to-clients"}

Mỗi client khai báo những ứng dụng mà người dùng của nó phải được cấp phát vào, qua trường `provisioningApps` trên bản ghi client. Hãy đặt trường này qua admin API của client (cấu hình nạp sẵn `Clients` không mang trường này). Việc tạo client gắn toàn bộ bản ghi, còn `PUT /api/v1/clients/{clientId}` gộp các trường bạn gửi lên client đã lưu, nên một request chỉ mang `provisioningApps` sẽ giữ nguyên phần còn lại của client:

```
PUT /api/v1/clients/web-app
{
  "provisioningApps": ["my-backend"]
}
```

Khi người dùng authorize qua `web-app`, họ được cấp phát vào `my-backend` nếu chưa được cấp phát trước đó.

## Giao thức TCC {#tcc-protocol}

Authagonal thực hiện ba loại lời gọi HTTP tới endpoint cấp phát của bạn. Tất cả đều dùng `POST` với body JSON và `Authorization: Bearer {ApiKey}`.

### Pha 1: Try {#phase-1-try}

**Request:** `POST {CallbackUrl}/try`

```json
{
  "transactionId": "a1b2c3d4...",
  "userId": "user-id",
  "email": "user@example.com",
  "firstName": "Jane",
  "lastName": "Doe",
  "organizationId": "org-id-or-null",
  "customAttributes": { "key": "value" }
}
```

Các trường null (bao gồm `customAttributes` khi người dùng không có thuộc tính nào) bị lược khỏi payload. `organizationId` là của chính tài khoản, và được bỏ đi khi người dùng đang bị đình chỉ hoặc đã bị xóa khỏi tổ chức đó.

**Response mong đợi:**

| Status | Body | Ý nghĩa |
|---|---|---|
| `200` | `{ "approved": true }` | Người dùng có thể được cấp phát. Ứng dụng tạo một bản ghi **đang chờ**. |
| `200` | `{ "approved": false, "reason": "..." }` | Người dùng bị từ chối. Không có bản ghi nào được tạo. |
| `2xx` | Body rỗng | Được coi là phê duyệt. |
| `2xx` | Body không phân tích được | Được coi là phê duyệt, trừ khi [kết nạp vào tổ chức](#organization-admission). |
| Khác 2xx | Bất kỳ | Được coi là thất bại. |

Hãy trả về một giá trị `approved` tường minh. Một response có body không đọc được dưới dạng JSON sẽ được coi là phê duyệt, nên một endpoint cấu hình sai trả `200` kèm một trang HTML sẽ chấp thuận mọi người dùng. [Kết nạp vào tổ chức](#organization-admission) là ngoại lệ: ở đó đây là một lỗi.

`transactionId` định danh lần thử cấp phát này. Ứng dụng của bạn nên lưu nó cùng với bản ghi đang chờ.

Một response phê duyệt cũng có thể trả về `organizationId`, `customAttributes` và `emailVerified`. Authagonal gộp chúng vào người dùng: `organizationId` chỉ được áp dụng nếu người dùng chưa có (các ứng dụng sau trong cùng giao dịch sẽ thấy giá trị đã gán trước đó), các mục `customAttributes` được gộp theo từng khóa, và `emailVerified: true` đánh dấu email của người dùng là đã xác nhận (dùng khi ứng dụng downstream đã xác minh địa chỉ; khi đó việc tự đăng ký sẽ bỏ qua email xác minh). Cả `organizationId` lẫn các thuộc tính đều được đưa lên token (claim `org_id`; thuộc tính tùy chỉnh qua cấu hình `UserClaims` của scope). Các giá trị đã gộp được lưu vào người dùng khi mọi ứng dụng đều đã confirm. Khi [kết nạp vào tổ chức](#organization-admission), `organizationId` bị bỏ qua.

Response cũng có thể trả về `alreadyExists: true` (kiểu boolean, mặc định `false` khi vắng mặt) để cho biết ứng dụng đã có người dùng này từ trước giao dịch này, ví dụ người dùng được chuyển sang bằng di trú thì tồn tại mà không có bản ghi cấp phát. Xem [Các ứng dụng người dùng đã có từ trước](#apps-the-user-already-had).

### Pha 2: Confirm {#phase-2-confirm}

Chỉ được gọi nếu **mọi** ứng dụng đều trả về `approved: true` ở pha try.

**Request:** `POST {CallbackUrl}/confirm`

```json
{
  "transactionId": "a1b2c3d4..."
}
```

**Response mong đợi:** `2xx` (body bất kỳ). Ứng dụng của bạn nâng bản ghi đang chờ thành đã xác nhận. Một response khác 2xx hoặc quá thời gian chờ (10 giây) được tính là confirm thất bại. Chỉ mã trạng thái được đọc, nên kích thước body không quan trọng. Phản hồi thành công có nghĩa là ứng dụng của bạn hiện đang có tài khoản của người dùng, bất kể đã trả lời `/try` thế nào: xem [Các ứng dụng người dùng đã có từ trước](#apps-the-user-already-had).

### Pha 3: Cancel {#phase-3-cancel}

Được gọi khi giao dịch thất bại, để dọn những gì nó để lại:

- Nếu try của **bất kỳ** ứng dụng nào bị từ chối, thất bại (response lớn hơn 1 MiB được tính là thất bại) hoặc quá thời gian chờ, **mọi ứng dụng đã được try đều nhận cancel**: cả các ứng dụng có try thành công lẫn ứng dụng có try thất bại, vì nó có thể đã làm một phần việc trước khi lời từ chối hoặc lỗi tới được Authagonal (đặc biệt, một try quá thời gian chờ có thể đã hoàn tất ở phía ứng dụng).
- Nếu confirm của một ứng dụng thất bại, ứng dụng thất bại và mọi ứng dụng chưa được confirm đều nhận cancel (xem [Khi confirm thất bại một phần](#on-partial-confirm-failure)).

Vì ứng dụng thất bại cũng bị cancel, một cancel có thể tới một ứng dụng không giữ bản ghi nào cho `transactionId`; hãy vẫn trả lời nó bằng `2xx`. Một ứng dụng đã có người dùng từ trước có thể được gửi cancel sau confirm của nó (xem [Các ứng dụng người dùng đã có từ trước](#apps-the-user-already-had)).

**Request:** `POST {CallbackUrl}/cancel`

```json
{
  "transactionId": "a1b2c3d4..."
}
```

**Response mong đợi:** `200` (body bất kỳ). Ứng dụng của bạn xóa bản ghi đang chờ.

Một cancel thất bại sẽ được gửi thêm một lần ngay lập tức, và nếu lần đó cũng thất bại thì Authagonal ghi log lỗi và tiếp tục: sau đó cancel không bao giờ được thử lại, vì việc ứng dụng của bạn tự hết hạn các bản ghi chưa xác nhận đã bao quát trường hợp này. Ứng dụng của bạn nên **dọn các bản ghi chưa được xác nhận sau một TTL** (ví dụ 1 giờ) như một lưới an toàn.

## Sơ đồ luồng {#flow-diagram}

```
Authorize Endpoint
    │
    ├─ User authenticated ✓
    ├─ Client requires apps: [A, B]
    ├─ User already provisioned into: [A]
    ├─ Need to provision: [B]
    │
    ├─ TRY B ──────────► App B: create pending record
    │   └─ approved: true
    │
    ├─ CONFIRM B ──────► App B: promote to confirmed
    │   └─ 200 OK
    │
    ├─ Store provision record (userId, "B")
    ├─ Issue authorization code
    └─ Redirect to client
```

### Khi thất bại {#on-failure}

```
    ├─ TRY A ──────────► App A: create pending record
    │   └─ approved: true
    │
    ├─ TRY B ──────────► App B: rejects
    │   └─ approved: false, reason: "No license available"
    │
    ├─ CANCEL A ───────► App A: delete pending record
    ├─ CANCEL B ───────► App B: delete whatever its try left
    │
    └─ Redirect with error=access_denied
```

### Khi confirm thất bại một phần {#on-partial-confirm-failure}

Nếu một lần confirm thất bại, Authagonal quay lui toàn bộ giao dịch:

1. Ứng dụng thất bại và mọi ứng dụng chưa được confirm nhận `POST {CallbackUrl}/cancel`.
2. Ứng dụng thất bại, rồi mọi ứng dụng đã confirm **trong giao dịch này** (mới nhất trước), được bù trừ bằng `DELETE {CallbackUrl}/users/{userId}` (cùng lời gọi với [thu hồi cấp phát](#deprovisioning)). Ứng dụng thất bại cũng bị xóa vì confirm của nó có thể đã thành công trước khi lỗi tới được Authagonal (quá thời gian chờ, kết nối bị ngắt khi đang trả lời), và cancel không làm gì với một ứng dụng đã qua confirm. Các ứng dụng mà người dùng đã được cấp phát vào từ một giao dịch trước đó được giữ nguyên (xem [Các ứng dụng người dùng đã có từ trước](#apps-the-user-already-had)).
3. Một lỗi cấp phát được phát ra, và đường gọi sẽ quay lui người dùng vừa tạo (hoặc, với authorize endpoint, trả về một lỗi).

Không có bản ghi cấp phát nào được ghi cho một giao dịch mà confirm đã thất bại, nên một lần thử lại sẽ thử lại tất cả các ứng dụng.

Việc bù trừ tương tự cũng chạy khi có thứ gì đó sau các lần confirm thất bại: ghi các bản ghi cấp phát, hoặc lưu các giá trị mà các ứng dụng đã gộp vào người dùng (`organizationId`, `customAttributes`, `emailVerified`). Mọi ứng dụng đã confirm trong giao dịch này đều nhận `DELETE`, và các bản ghi cấp phát mà giao dịch đã ghi sẽ bị xóa.

## Thất bại và bù trừ {#failure-and-compensation}

| Thất bại ở đâu | Authagonal làm gì |
|---|---|
| Trước lần try đầu tiên (không đọc được danh sách ứng dụng hoặc các bản ghi cấp phát của người dùng, hoặc một ứng dụng không có cấu hình) | Chưa có gì được gọi, nên không có gì bị cancel. Một lỗi cấp phát được phát ra và bên gọi quay lui. |
| Một try bị từ chối, thất bại hoặc quá thời gian chờ | Mọi ứng dụng đã được try, kể cả ứng dụng thất bại, đều nhận `/cancel`. |
| Một confirm thất bại | Ứng dụng thất bại và mọi ứng dụng chưa confirm nhận `/cancel`; ứng dụng thất bại và mọi ứng dụng đã confirm trước nó nhận `DELETE`. |
| Ghi các bản ghi cấp phát hoặc lưu phần gộp thất bại | Mọi ứng dụng đã confirm trong giao dịch này đều nhận `DELETE`. |
| Một `DELETE` bù trừ chưa hoàn tất | Được gửi thêm một lần ngay lập tức; nếu vẫn chưa hoàn tất, nó trở thành **còn nợ** (bên dưới). |

Mọi lỗi bên trong quá trình cấp phát, kể cả lỗi đọc store trước lần try đầu tiên, đều tới bên gọi dưới dạng một lỗi cấp phát, nên cơ chế quay lui của bên gọi sẽ chạy. Việc bù trừ vẫn chạy ngay cả khi request khởi đầu nó đã bị bỏ dở: client ngắt kết nối không thể để lại một tài khoản ứng dụng mồ côi.

### Các DELETE bù trừ và các lệnh xóa còn nợ {#compensating-deletes-and-owed-deletes}

Một `DELETE {CallbackUrl}/users/{userId}` bù trừ được coi là **hoàn tất** khi ứng dụng trả lời `2xx` hoặc `404` (nó không giữ tài khoản nào cho người dùng đó, đúng là điều mà lệnh xóa nhằm tới). Mọi câu trả lời khác, hoặc không có câu trả lời, đều là chưa hoàn tất.

Một `DELETE` chưa hoàn tất sẽ được gửi lại ngay lập tức. Nếu lần đó cũng thất bại, nó được ghi nhận là **còn nợ**: một bản ghi cho mỗi cặp người dùng và ứng dụng, trong một bảng riêng (`OwedCompensations`, như nhau trên Azure Table Storage, DynamoDB và SQL) không bao giờ được đọc như một bản ghi cấp phát, nên một lệnh xóa còn nợ không bao giờ bị nhầm với việc người dùng đã được cấp phát vào ứng dụng đó. Bản ghi mang id giao dịch, thời điểm lệnh xóa trở thành còn nợ, số lần đã thử lại và câu trả lời gần nhất của ứng dụng.

Sau đó bộ thử lại bù trừ còn nợ (owed-compensation retrier) gửi lại `DELETE` cho tới khi ứng dụng trả lời `2xx` hoặc `404`, rồi xóa bản ghi. Bộ này:

- gửi lần đầu một phút sau khi lệnh xóa trở thành còn nợ, và sau mỗi lần thất bại thì chờ gấp đôi thời gian trước, tối đa một giờ; nó giữ ở mức một giờ và **không bao giờ bỏ cuộc**, ghi log mọi lần thử và câu trả lời của ứng dụng;
- chỉ chạy trên leader của cluster (một node độc lập luôn là leader), và đọc bảng còn nợ mỗi năm phút khi chưa có gì đến hạn sớm hơn;
- tiếp tục thử lại với một ứng dụng không còn được cấu hình, vì lệnh xóa vẫn còn nợ, miễn là host còn cấu hình ít nhất một ứng dụng;
- bỏ một lệnh xóa còn nợ mà không gửi khi người dùng sau đó đã lại được cấp phát vào ứng dụng đó (có bản ghi cấp phát mới hơn khoản nợ), vì gửi nó sẽ xóa tài khoản mà giao dịch sau đã tạo;
- được đăng ký bởi `AddAuthagonal`. Một host dựng bằng `AddAuthagonalCore` và tự đăng ký các store của mình thì đăng ký nó bằng `AddHostedService<OwedCompensationRetrier>()`; một host không đăng ký `IOwedCompensationStore` thì không thể ghi nợ gì: bộ thử lại dừng ngay, và một DELETE bù trừ thất bại hai lần chỉ được ghi log mức Error rồi bị bỏ, nên tài khoản trên ứng dụng vẫn còn và phải được xóa thủ công. Host như vậy nên đăng ký một `IOwedCompensationStore`.

Một host không cấu hình ứng dụng cấp phát nào thì không bao giờ đọc bảng `OwedCompensations` và không thấy gì trong số này. Các lệnh xóa còn nợ từ thời còn ứng dụng vẫn được lưu giữ và được xử lý lại khi có một ứng dụng được cấu hình. `OwedCompensations` nằm trong các bảng [sao lưu](backup-restore#default-tables) mặc định.

### Các ứng dụng người dùng đã có từ trước {#apps-the-user-already-had}

Một lần cấp phát lại cưỡng bức (`ReprovisionAsync`) chạy lại mọi ứng dụng ngay cả khi người dùng đã có bản ghi cấp phát. Việc bù trừ không bao giờ gửi `DELETE` tới một ứng dụng như vậy, chỉ gửi `/cancel`: một lần cấp phát lại thất bại không được lấy đi tài khoản ứng dụng mà người dùng đang có. Vì vậy `/cancel` cũng phải hoàn tác `/confirm` của giao dịch đó. Điều tương tự áp dụng khi một giao dịch khác đã ghi nhận người dùng trong ứng dụng trong lúc giao dịch này đang chạy (cùng một yêu cầu được gửi hai lần): ứng dụng nhận `/cancel`, và bản ghi được giữ lại.

Ngoài ra, Authagonal chỉ biết một tài khoản qua bản ghi cấp phát của nó. Một ứng dụng đã có người dùng mà không có bản ghi đó, ví dụ ứng dụng có người dùng được chuyển sang bằng [công cụ di trú](migration), cho biết điều này bằng cách trả lời `/try` với `alreadyExists: true`. Trong giao dịch đó, ứng dụng được xử lý như ứng dụng người dùng đã có từ trước: chỉ nhận `/cancel` và không bao giờ nhận `DELETE`, dù ngay lúc đó hay dưới dạng khoản xóa còn nợ. Bản ghi cấp phát vẫn được ghi khi giao dịch thành công và bị xóa khi giao dịch thất bại.

Ứng dụng như vậy vẫn phải đảm bảo có tài khoản khi `/confirm`. Phản hồi thành công cho `/confirm` có nghĩa là ứng dụng hiện đang có tài khoản của người dùng, bất kể đã trả lời `/try` thế nào: giữa hai lời gọi đó, một lần đăng nhập khác của cùng người này có thể đã thất bại và khiến tài khoản bị xóa. Ứng dụng phát hiện tài khoản không còn thì tạo lại, hoặc trả lời `/confirm` bằng lỗi; lỗi đó làm giao dịch thất bại, để lần đăng nhập tiếp theo hỏi lại.

### Quay lui người dùng vừa tạo {#rollback-of-a-created-user}

Các đường tạo người dùng rồi cấp phát cho họ đều quay lui qua **một cơ chế quay lui dùng chung** khi việc cấp phát thất bại:

| Bên gọi | Câu trả lời |
|---|---|
| Tự đăng ký (`POST /api/auth/register`) | `422`, `provisioning_rejected` |
| Quản trị viên tạo (`POST /api/v1/profile/`) | `422`, `provisioning_rejected` |
| SAML ACS | `400`, `provisioning_rejected` |
| Callback OIDC | `400`, `provisioning_rejected` |
| Tạo qua SCIM (`POST /scim/v2/Users`), theo phạm vi client | SCIM `400`, `scimType: invalidValue` |
| SCIM, theo phạm vi tổ chức | Xem [Kết nạp vào tổ chức](#organization-admission) |

Việc quay lui gỡ mọi thứ mà lần tạo đã tạo ra cho người dùng đó, theo thứ tự này: các bản ghi cấp phát của người dùng, mục chỉ mục external-id của SCIM mà lần tạo đã đặt (chỉ lần tạo qua SCIM mới đặt một mục), và người dùng. Một request gửi lại sau đó không thấy gì của request đầu và thành công. Mỗi lần gỡ chạy riêng, không bao giờ dùng cancellation token của request, nên một client ngắt kết nối không thể để người dùng bị gỡ dở dang. Một lần gỡ thất bại không làm dừng các lần còn lại; khi tất cả đã được thử, các lỗi được ném cùng nhau, nên bên gọi không bao giờ báo một lần quay lui không xảy ra (khi đó câu trả lời trong bảng không được gửi). Các lệnh xóa còn nợ không thuộc phần quay lui: chúng mô tả những lệnh xóa vẫn phải thực hiện từ các ứng dụng downstream và tồn tại lâu hơn người dùng.

Mỗi bên gọi giữ câu trả lời riêng của mình, như trong bảng; chỉ phần gỡ bỏ là dùng chung.

## Kết nạp vào tổ chức {#organization-admission}

Khi [thư mục](scim#organization-scoped-scim) của một tổ chức biến một người thành thành viên `active`, hoặc mở lại tài khoản đã đóng của họ, mọi ứng dụng cấp phát đều được hỏi trước. Các thay đổi về tên, vai trò hay nhóm, việc vô hiệu hóa và `DELETE` thì không hỏi.

Đây là một giao dịch như mọi giao dịch khác, với các khác biệt sau:

- Mọi ứng dụng được cấu hình đều được hỏi, kể cả ứng dụng đã có người đó.
- `organizationId` trong `/try` là tổ chức đang được gia nhập, bất kể giá trị của chính tài khoản là gì.
- **Hãy phê duyệt `/try` cho một người mà bạn đã tính trong tổ chức đó, mà không chiếm thêm chỗ thứ hai.**
- **`/cancel` phải hoàn tác cả `/confirm` lẫn `/try` của giao dịch đó.** Ứng dụng đã có người đó từ trước không bao giờ được gửi `DELETE` (xem [Các ứng dụng người dùng đã có từ trước](#apps-the-user-already-had)).
- Phản hồi `2xx` có body không đọc được là một lỗi, không phải phê duyệt. Body rỗng là phê duyệt.
- `organizationId` trong phản hồi bị bỏ qua. `customAttributes` và `emailVerified` được gộp vào, và được gỡ ra lại nếu việc kết nạp thất bại.
- Bản ghi thành viên được ghi sau khi mọi ứng dụng đã confirm. Nếu lần ghi đó thất bại, các ứng dụng được bù trừ như khi confirm thất bại.

| Kết quả | Phản hồi SCIM |
|---|---|
| Một ứng dụng trả lời `"approved": false` | `400 invalidValue`, kèm `reason` của ứng dụng |
| Mọi lỗi khác | `503`; có thể gửi lại request |

Trong cả hai trường hợp không ai được cho vào, và tài khoản được tạo cho request đó bị xóa.

**Orchestrator của riêng bạn.** `IProvisioningOrchestrator.ProvisionOrganizationMemberAsync(user, organizationId, commit, ct)` có một cài đặt mặc định chạy `ReprovisionAsync` rồi `commit`. Một cài đặt hiện có vẫn biên dịch được, nhưng các ứng dụng của nó không được cho biết tổ chức và vẫn giữ chỗ khi `commit` thất bại. Hãy override nó nếu một ứng dụng đếm số chỗ. Chỉ chạy `commit` sau khi mọi ứng dụng đã đồng ý. Để trả `400` kèm lý do của ứng dụng, hãy ném một `ProvisioningException` với `Refused = true`; mọi lỗi khác là `503`.

## Callback nhóm {#group-callbacks}

Một ứng dụng có `ReceiveGroups` được hỏi về từng thay đổi mà một thư mục thực hiện trên [các nhóm SCIM](scim#groups) của một tổ chức, và có thể từ chối thay đổi đó. Các nhóm của token theo phạm vi client không được gửi. Các lời gọi là `POST {CallbackUrl}/groups/try`, sau đó `/groups/confirm` hoặc `/groups/cancel`, với `Authorization: Bearer {ApiKey}`.

Một công cụ thiết kế cấp cho mỗi thành viên của `Design team` một chỗ trong một nhóm giấy phép sẽ nhận được nội dung sau ở `/groups/try`:

```json
{
  "transactionId": "a1b2c3d4...",
  "organizationId": "org_acme",
  "change": "upsert",
  "group": { "id": "group-id", "externalId": "directory-group-id", "displayName": "Design team" },
  "addMembers": ["user-id-1", "user-id-2"],
  "removeMembers": []
}
```

`change` là `upsert` hoặc `delete`. `externalId` được bỏ ra khi nhóm không có. Một lần xóa liệt kê các thành viên của nhóm trong `removeMembers`. `/groups/confirm` có cùng body, với các thành viên đúng như đã được ghi. `/groups/cancel` có:

```json
{ "transactionId": "a1b2c3d4...", "organizationId": "org_acme" }
```

Các phản hồi cho `/groups/try`:

| Status | Body | Ý nghĩa |
|---|---|---|
| `2xx` | Rỗng, hoặc `{ "approved": true }` | Đồng ý. |
| `2xx` | `{ "approved": false, "reason": "..." }` | Thay đổi bị từ chối. |
| `2xx` | `{ "refusedMembers": [{ "userId": "user-id-2", "reason": "No place left" }] }` | Đồng ý, ngoại trừ những người này. |
| `2xx` | Body không đọc được | Thất bại. |
| Không phải 2xx | Bất kỳ | Thất bại. |

- Thứ tự là: `/groups/try` của mọi ứng dụng, rồi nhóm được ghi, rồi `/groups/confirm` của mọi ứng dụng.
- Một lời từ chối là `400 invalidValue` trả cho thư mục, kèm `reason`. Các ứng dụng đã đồng ý được gửi `/groups/cancel`.
- `refusedMembers` chỉ có giá trị với những người trong `addMembers` hoặc `removeMembers`. Với `PATCH`, phần còn lại của thay đổi được thực hiện rồi phản hồi là `400`. Với `POST`, `PUT` và `DELETE`, toàn bộ thay đổi bị từ chối.
- Khi thất bại, nhóm được giữ nguyên như trước và phản hồi là `503`; thư mục gửi lại request. `/groups/cancel` phải hoàn tác `/groups/try` hoặc `/groups/confirm` của giao dịch đó.
- Nếu nhóm thay đổi trong khi các ứng dụng đang được hỏi, khiến thay đổi vượt quá những gì chúng đã chấp thuận, chúng được hỏi lại với một `transactionId` mới. Sau ba vòng, phản hồi là `503`.
- `/groups/try` chờ trong `TryTimeoutSeconds`; confirm và cancel chờ 10 giây. Một cancel thất bại được gửi thêm một lần, nên bạn hãy tự cho hết hạn các bản ghi chưa được confirm.

Người rời tổ chức hoặc bị tạm ngưng không được gửi tới đây. Các [sự kiện tổ chức](organizations#organization-events) `organization.member.removed` và `organization.member.suspended` là thông báo duy nhất.

## Tùy biến cách phân giải ứng dụng {#custom-app-resolution}

Thư viện tự chọn nguồn ứng dụng cho bạn:

- Khi một `IProvisioningAppStore` được đăng ký, điều mà các provider Azure Table, AWS và SQL đều làm, ứng dụng được lấy từ store (`StoreProvisioningAppProvider`) và được quản lý qua admin API bên dưới.
- Nếu không, chúng được đọc từ mục cấu hình `ProvisioningApps` (`ConfigProvisioningAppProvider`).

Đăng ký `IProvisioningAppProvider` của riêng bạn trước `AddAuthagonal` để phân giải ứng dụng theo cách khác, ví dụ theo từng tenant; giá trị mặc định của thư viện chỉ được thêm nếu chưa có cái nào được đăng ký:

```csharp
builder.Services.AddSingleton<IProvisioningAppProvider, MyAppProvider>();
builder.Services.AddAuthagonal(builder.Configuration);
```

Provider trả về danh sách ứng dụng và callback URL của chúng. `TccProvisioningOrchestrator` gọi Try/Confirm/Cancel trên từng ứng dụng.

> **Theo mặc định, `CallbackUrl` phải định tuyến công khai được.** Authagonal kiểm tra nó khi được ghi và kiểm tra lại ở mỗi request mà nó thực hiện, từ chối các đích loopback, RFC1918, link-local và `.internal`/`.local` (callback cấp phát là một URL do server tải). Một ứng dụng cấp phát chạy bên trong mạng riêng của bạn là cách triển khai được hỗ trợ: hãy khai báo nó trong [`Auth:AllowedInternalTargets`](configuration#outbound-fetches-ssrf-guard).

### Admin API {#admin-api}

Các ứng dụng nằm trong store được quản lý tại `/api/v1/provisioning/apps` (policy `IdentityAdmin`; mọi thay đổi đều được ghi audit):

| Route | Hành vi |
|---|---|
| `GET /` | `{ "apps": [{ "appId", "name", "callbackUrl", "hasApiKey", "tryTimeoutSeconds", "receiveGroups" }], "limit": n }`. API key không bao giờ được trả về, chỉ có `hasApiKey`. `limit` là hạn mức ứng dụng, null khi không có hạn mức. |
| `POST /` | Tạo mới. `name` và `callbackUrl` là bắt buộc; `apiKey`, `tryTimeoutSeconds` và `receiveGroups` (mặc định `false`) là tùy chọn. Một `appId` dài 12 ký tự được tạo ra. Vượt hạn mức thì trả `400 provisioning_app_limit`. |
| `PUT /{appId}` | Thay thế `name`, `callbackUrl` và `tryTimeoutSeconds` (cả `name` lẫn `callbackUrl` lại là bắt buộc). `apiKey` bị bỏ trống hoặc null thì khóa được giữ nguyên; một chuỗi rỗng sẽ xóa nó. `receiveGroups` bị bỏ trống thì được giữ nguyên. `404 app_not_found` với ứng dụng không xác định. |
| `DELETE /{appId}` | `{ "removed": true }`. |
| `POST /{appId}/test` | Gửi một lời gọi Try với người dùng thử nghiệm cố định (`test-user`, `test@example.com`) tới ứng dụng, với thời gian chờ 10 giây. Trả về `{ "success", "statusCode", "body" }` (body bị cắt còn 1000 ký tự). Lỗi kết nối trả về `success: false, statusCode: 0` thay vì một status lỗi. |

`callbackUrl` phải là một URL `http` hoặc `https` tuyệt đối trên một host bên ngoài, như mô tả ở trên. `tryTimeoutSeconds` bị kẹp trong khoảng 5 tới 300 giây. `appId` là giá trị mà client liệt kê trong `provisioningApps`.

## Thu hồi cấp phát {#deprovisioning}

Khi người dùng bị xóa qua admin API (`DELETE /api/v1/profile/{userId}`) hoặc bị thu hồi cấp phát qua SCIM bởi một token theo phạm vi client (`DELETE /scim/v2/Users/{id}`, một thao tác xóa mềm làm vô hiệu hóa người dùng), Authagonal gọi `DELETE {CallbackUrl}/users/{userId}` trên từng ứng dụng mà người dùng đã được cấp phát vào, với thời gian chờ 10 giây, và xóa bản ghi cấp phát. Việc này chỉ là cố gắng hết mức: lỗi được ghi log nhưng không chặn việc xóa. Ứng dụng không còn được cấu hình sẽ bị bỏ qua kèm một cảnh báo.

Một `DELETE` SCIM [theo phạm vi tổ chức](scim#organization-scoped-scim) không gọi ứng dụng nào: nó kết thúc một tư cách thành viên, và sự kiện tổ chức `organization.member.removed` cho biết điều đó.

`ReprovisionAsync` trên `IProvisioningOrchestrator` chạy lại Try và Confirm cho mọi ứng dụng ngay cả khi người dùng đã được cấp phát. Thư viện dùng nó khi một tài khoản không mật khẩu được nhận lại (xem [Nâng cấp người dùng](user-upgrade)); một lần đăng nhập lại thông thường thì không bao giờ.

## Triển khai các endpoint upstream {#implementing-the-upstream-endpoints}

### Ví dụ tối giản (Node.js/Express) {#minimal-example-nodejsexpress}

```javascript
const pending = new Map(); // transactionId → user data

app.post('/provisioning/try', (req, res) => {
  const { transactionId, userId, email } = req.body;

  // Your business logic: can this user be provisioned?
  if (!isAllowed(email)) {
    return res.json({ approved: false, reason: 'Domain not allowed' });
  }

  // Store pending record with TTL
  pending.set(transactionId, { userId, email, createdAt: Date.now() });

  res.json({ approved: true });
});

app.post('/provisioning/confirm', (req, res) => {
  const { transactionId } = req.body;
  const data = pending.get(transactionId);

  if (data) {
    createUser(data); // Promote to real record
    pending.delete(transactionId);
  }

  res.sendStatus(200);
});

app.post('/provisioning/cancel', (req, res) => {
  pending.delete(req.body.transactionId);
  res.sendStatus(200);
});

// Cleanup unconfirmed records older than 1 hour
setInterval(() => {
  const cutoff = Date.now() - 3600000;
  for (const [id, data] of pending) {
    if (data.createdAt < cutoff) pending.delete(id);
  }
}, 600000);
```
