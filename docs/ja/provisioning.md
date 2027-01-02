---
layout: default
title: プロビジョニング
locale: ja
---

# TCC プロビジョニング

Authagonal は、**Try-Confirm-Cancel (TCC)** パターンを使って下流のアプリケーションにユーザーをプロビジョニングします。これにより、ユーザーがアクセスを得る前にすべてのアプリが合意し、いずれかのアプリが拒否した場合はきれいにロールバックされます。

## プロビジョニングが実行されるタイミング {#when-provisioning-runs}

プロビジョニングは、作成の経路にかかわらず、ユーザーが作成されるたびに自動的に実行されます。ただし、招待されたユーザーは招待時ではなく、`ProvisioningApps` を持つクライアントで初めて認可するときにプロビジョニングされます。

| エンドポイント | きっかけ |
|---|---|
| `POST /api/v1/profile/` | 管理者によるユーザーの作成 |
| `POST /api/auth/register` | セルフサービス登録 |
| SAML ACS (`POST /saml/{id}/acs`) | 初回の SSO ログイン (新規ユーザー) |
| OIDC コールバック (`GET /oidc/callback`) | 初回の SSO ログイン (新規ユーザー) |
| SCIM (`POST /scim/v2/Users`) | アイデンティティプロバイダーによるプロビジョニング |
| `GET /connect/authorize` | `ProvisioningApps` を持つクライアントを通じた初回の認可 |

すでにプロビジョニング済みのアプリとユーザーの組み合わせは省略されます (`UserProvisions` テーブルで追跡されます)。SCIM 経由の[組織への受け入れ](#organization-admission)では、すべてのアプリに改めて確認します。組織スコープの `POST` で `active: false` を指定した場合は、どのアプリにも確認せずにアカウントを作成します。

ユーザー作成の経路では、**設定されたすべてのアプリ**にプロビジョニングします。認可エンドポイントは、クライアントの `ProvisioningApps` リストにあるアプリにだけプロビジョニングします。

**拒否された場合:** いずれかのプロビジョニングのアプリが Try フェーズでユーザーを拒否した場合、コールバックが失敗した場合、または確認の後でトランザクションが失敗した場合は、そのユーザーについて何かを保持している可能性のあるすべてのアプリがキャンセルまたは補償され ([失敗と補償](#failure-and-compensation)を参照)、新しく作成されたユーザーは、ユーザーを作成する各経路が共有する 1 つのロールバックによって元に戻されます ([作成されたユーザーのロールバック](#rollback-of-a-created-user)を参照)。ユーザーは、Authagonal とプロビジョニングされたすべてのアプリの両方に存在するか、どこにも存在しないかのどちらかになります。これにより、中途半端に作成されたユーザーが残るのを防ぎます。呼び出し元に返されるものは経路によって異なります。

| 経路 | レスポンス |
|---|---|
| 管理者による作成 (`POST /api/v1/profile/`)、セルフサービス登録 | 拒否の理由を含む `422 Unprocessable Entity` |
| SAML ACS、OIDC コールバック | `400 Bad Request`、`{ "error": "provisioning_rejected", "message": "..." }` |
| SCIM での作成、クライアントスコープ | SCIM の `400`、`scimType: invalidValue`、固定のメッセージ付き (下流のアプリのテキストはアイデンティティプロバイダーに返されません) |
| SCIM、組織スコープ | [組織への受け入れ](#organization-admission)を参照 |
| パスワードのないアカウントの引き継ぎの確認 | JSON の `400 provisioning_rejected`、またはブラウザでのクリックの場合は `/login?error=provisioning_rejected&error_description=...` へのリダイレクト ([ユーザーのアップグレード](user-upgrade)を参照) |
| `GET /connect/authorize` | `error=access_denied` を付けてクライアントにリダイレクト |

管理者による作成のリクエストは `skipProvisioning: true` を受け付けます。これは、それ自体がプロビジョニングの対象であり、ユーザーのセットアップの途中で自分のコールバックが再び呼び出されることを望まないファーストパーティの呼び出し元のためのものです。そのユーザーについては何もプロビジョニングされず、どのアプリも呼び出されません。

## 設定 {#configuration}

### 1. プロビジョニングのアプリを定義する
{: id="1-define-provisioning-apps"}

`appsettings.json` で次のように指定します。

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

`TryTimeoutSeconds` は任意です (既定値 60)。この値がそのまま適用されるのは、SCIM が誰かを組織に追加するとき、または再び有効にするときの Try と、`/groups/try` です。それ以外の Try (登録、サインイン、管理者による作成) は、この値にかかわらず最長 10 秒で打ち切られます。下流のアプリがこの 2 つの Try で実際の処理を行う場合は値を大きくしてください。Confirm、Cancel、Deprovision は常に短い固定のタイムアウト (10 秒) を使い、調整はできません。これらは常に軽い処理であるべきです。構成で 0 以下の値を設定すると、ホストは起動を中止し、その設定名を示します。

`ProvisioningApps` 設定セクションが読み込まれるのは、`IProvisioningAppStore` が登録されていない場合だけです。Azure Table、AWS、SQL の各プロバイダーはそれぞれこれを登録し、その場合ライブラリは代わりにストアからアプリを解決します ([カスタムのアプリ解決](#custom-app-resolution)を参照)。そのため、永続的なプロバイダーを使う場合は、`appsettings.json` ではなく管理 API でアプリを定義してください。

`ReceiveGroups` は任意です (既定値 `false`)。有効にすると、アプリは[グループコールバック](#group-callbacks)も受け取ります。

### 2. アプリをクライアントに割り当てる
{: id="2-assign-apps-to-clients"}

各クライアントは、クライアントレコードの `provisioningApps` フィールドで、自身のユーザーをどのアプリにプロビジョニングする必要があるかを宣言します。これはクライアントの管理 API で設定してください (`Clients` の初期投入の設定にはこのフィールドがありません)。クライアントを作成するとレコード全体がバインドされ、`PUT /api/v1/clients/{clientId}` は送信したフィールドを保存済みのクライアントにマージします。そのため、`provisioningApps` だけを含むリクエストは、クライアントの他の部分を変更しません。

```
PUT /api/v1/clients/web-app
{
  "provisioningApps": ["my-backend"]
}
```

ユーザーが `web-app` を通じて認可すると、まだプロビジョニングされていなければ `my-backend` にプロビジョニングされます。

## TCC プロトコル {#tcc-protocol}

Authagonal は、プロビジョニングのエンドポイントに対して 3 種類の HTTP 呼び出しを行います。いずれも JSON ボディと `Authorization: Bearer {ApiKey}` を伴う `POST` です。

### フェーズ 1: Try {#phase-1-try}

**リクエスト:** `POST {CallbackUrl}/try`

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

null のフィールド (ユーザーに属性がない場合の `customAttributes` を含む) は、ペイロードから省略されます。`organizationId` はアカウント自身のものです。本人がその組織で停止されているか削除されている間は省略されます。

**想定されるレスポンス:**

| ステータス | ボディ | 意味 |
|---|---|---|
| `200` | `{ "approved": true }` | ユーザーをプロビジョニングできます。アプリは**保留中**のレコードを作成します。 |
| `200` | `{ "approved": false, "reason": "..." }` | ユーザーは拒否されます。レコードは作成されません。 |
| `2xx` | 空のボディ | 承認として扱われます。 |
| `2xx` | 解析できないボディ | 承認として扱われます。ただし、[組織への受け入れ](#organization-admission)は除きます。 |
| 2xx 以外 | 任意 | 失敗として扱われます。 |

`approved` の値を明示的に返してください。ボディを JSON として読み取れないレスポンスは承認として扱われるため、HTML ページを付けて `200` を返すよう誤って設定されたエンドポイントは、すべてのユーザーを承認してしまいます。[組織への受け入れ](#organization-admission)は例外で、この場合は失敗になります。

`transactionId` は、このプロビジョニングの試行を識別します。アプリはこれを保留中のレコードとともに保存してください。

承認したレスポンスでは、`organizationId`、`customAttributes`、`emailVerified` を返すこともできます。Authagonal はそれらをユーザーにマージします。`organizationId` はユーザーがまだ持っていない場合にのみ適用され (同じトランザクション内の後のアプリには、先に割り当てられた値が見えます)、`customAttributes` のエントリはキーごとにマージされ、`emailVerified: true` はユーザーのメールアドレスを確認済みにします (下流のアプリがすでにアドレスを確認済みの場合に使います。その場合、セルフサービス登録は確認メールを省略します)。`organizationId` と属性はどちらもトークンに載ります (`org_id` クレーム。カスタム属性はスコープの `UserClaims` の設定によります)。マージされた値は、すべてのアプリが確認した時点でユーザーに保存されます。[組織への受け入れ](#organization-admission)では、`organizationId` は無視されます。

また、`alreadyExists: true` (真偽値。省略時は `false`) を返して、このトランザクションより前からアプリがこのユーザーを持っていたことを伝えることもできます。移行で取り込まれたユーザーがプロビジョニングのレコードなしで存在する場合がこれにあたります。[ユーザーがすでに持っていたアプリ](#apps-the-user-already-had)を参照してください。

### フェーズ 2: Confirm {#phase-2-confirm}

Try フェーズで**すべての**アプリが `approved: true` を返した場合にのみ呼び出されます。

**リクエスト:** `POST {CallbackUrl}/confirm`

```json
{
  "transactionId": "a1b2c3d4..."
}
```

**想定されるレスポンス:** `2xx` (ボディは任意)。アプリは保留中のレコードを確定済みに昇格させます。2xx 以外のレスポンスやタイムアウト (10 秒) は、確認の失敗として扱われます。読み取られるのはステータスだけなので、ボディの大きさは影響しません。成功の応答は、`/try` に何と答えたかにかかわらず、アプリが今そのユーザーのアカウントを持っていることを意味します。[ユーザーがすでに持っていたアプリ](#apps-the-user-already-had)を参照してください。

### フェーズ 3: Cancel {#phase-3-cancel}

トランザクションが失敗したときに、残されたものを後始末するために呼び出されます。

- **いずれかの**アプリの Try が拒否された、失敗した (1 MiB を超える応答は失敗とみなされます)、またはタイムアウトした場合、**Try を試行済みのすべてのアプリに Cancel が送られます**。Try が成功したアプリに加えて、Try が失敗したアプリにも送られます。拒否や失敗が Authagonal に届く前にそのアプリが何らかの処理を行っていた可能性があるためです (特にタイムアウトした Try は、アプリ側では完了していることがあります)。
- アプリの Confirm が失敗した場合は、失敗したアプリと、まだ確認されていないすべてのアプリに Cancel が送られます ([一部の確認が失敗した場合](#on-partial-confirm-failure)を参照)。

失敗したアプリにも Cancel が送られるため、`transactionId` に対するレコードを持たないアプリに Cancel が届くことがあります。その場合でも `2xx` で応答してください。ユーザーをすでに保持していたアプリには、確認の後にキャンセルが送られることがあります ([ユーザーがすでに持っていたアプリ](#apps-the-user-already-had)を参照)。

**リクエスト:** `POST {CallbackUrl}/cancel`

```json
{
  "transactionId": "a1b2c3d4..."
}
```

**想定されるレスポンス:** `200` (ボディは任意)。アプリは保留中のレコードを削除します。

失敗した Cancel はただちにもう一度送られ、それも失敗した場合、Authagonal はエラーをログに出力して処理を続けます。その後に Cancel が再試行されることはありません。アプリ自身による確定されていないレコードの有効期限切れがそれを補うからです。安全策として、アプリは**確定されていないレコードを TTL (たとえば 1 時間) の後に回収する**必要があります。

## フロー図 {#flow-diagram}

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

### 失敗した場合 {#on-failure}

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

### 一部の確認が失敗した場合 {#on-partial-confirm-failure}

確認が失敗すると、Authagonal はトランザクション全体をロールバックします。

1. 失敗したアプリと、まだ確認されていないすべてのアプリには `POST {CallbackUrl}/cancel` が送られます。
2. 失敗したアプリ、続いて**このトランザクションで**すでに確認したすべてのアプリ (新しいものから順) には、`DELETE {CallbackUrl}/users/{userId}` ([プロビジョニング解除](#deprovisioning)と同じ呼び出し) で補償処理が行われます。失敗したアプリにも削除を送るのは、失敗が Authagonal に届く前にそのアプリの確認が成立していた可能性があるためです (タイムアウトや、応答の途中で切断された接続など)。確認を過ぎたアプリに対しては、Cancel は何もしません。以前のトランザクションでユーザーがプロビジョニングされたアプリには手を付けません ([ユーザーがすでに持っていたアプリ](#apps-the-user-already-had)を参照)。
3. プロビジョニングのエラーが発生し、呼び出し元の経路は新しく作成されたユーザーをロールバックします (認可エンドポイントの場合はエラーで応答します)。

確認が失敗したトランザクションについては、プロビジョニングのレコードは書き込まれません。そのため、再試行ではすべてのアプリが再び試行されます。

確認の後で何かが失敗した場合にも、同じ補償処理が実行されます。失敗するのは、プロビジョニングのレコードの書き込みか、アプリがユーザーにマージした値 (`organizationId`、`customAttributes`、`emailVerified`) の保存です。このトランザクションで確認されたすべてのアプリに `DELETE` が送られ、このトランザクションが書き込んだプロビジョニングのレコードは削除されます。

## 失敗と補償 {#failure-and-compensation}

| 失敗する場所 | Authagonal の動作 |
|---|---|
| 最初の Try より前 (アプリの一覧やユーザーのプロビジョニングのレコードを読み取れない、またはアプリに設定がない) | まだ何も呼び出していないため、キャンセルするものはありません。プロビジョニングのエラーが発生し、呼び出し元がロールバックします。 |
| Try が拒否された、失敗した、またはタイムアウトした | Try を試行済みのすべてのアプリ (失敗したアプリを含む) に `/cancel` が送られます。 |
| Confirm が失敗した | 失敗したアプリと、確認されていないすべてのアプリに `/cancel` が送られます。失敗したアプリと、それより前に確認されたすべてのアプリには `DELETE` が送られます。 |
| プロビジョニングのレコードの書き込み、またはマージの保存が失敗した | このトランザクションで確認されたすべてのアプリに `DELETE` が送られます。 |
| 補償の `DELETE` が完了しなかった | ただちにもう一度送られ、それでも完了しない場合は**未履行 (owed)** になります (後述)。 |

プロビジョニングの内部で起きたあらゆる失敗は、最初の Try より前のストアの読み取りも含めて、プロビジョニングのエラーとして呼び出し元に届き、呼び出し元のロールバックが実行されます。補償は、それを開始したリクエストが放棄された場合でも実行されます。クライアントが切断しても、アプリのアカウントが残ることはありません。

### 補償の DELETE と未履行の削除 {#compensating-deletes-and-owed-deletes}

補償の `DELETE {CallbackUrl}/users/{userId}` は、アプリが `2xx` または `404` (そのユーザーのアカウントを持っていない。これは削除が目指していた状態です) で応答した場合に**完了**とみなされます。それ以外の応答、または応答がない場合は、完了していません。

完了しなかった `DELETE` は、ただちにもう一度送られます。それも失敗した場合は、**未履行 (owed)** として記録されます。これはユーザーとアプリごとに 1 件のレコードで、専用のテーブル (Azure Table Storage、DynamoDB、SQL のいずれでも `OwedCompensations`) に保存され、プロビジョニングのレコードとして読み取られることはありません。そのため、未履行の削除が、ユーザーがそのアプリにプロビジョニングされていることだと誤解されることはありません。レコードには、トランザクション ID、削除が未履行になった日時、再試行の回数、アプリが最後に返した応答が含まれます。

その後は、未履行補償の再試行ジョブが、アプリが `2xx` または `404` で応答するまで `DELETE` を送り直し、応答があったらレコードを削除します。このジョブは次のように動作します。

- 未履行になってから 1 分後に最初の送信を行い、失敗するたびに待機時間を 2 倍にして最大 1 時間まで延ばします。1 時間で頭打ちとなり、**あきらめることはなく**、すべての試行とアプリの応答をログに出力します。
- クラスターのリーダーでのみ実行され (スタンドアロンのノードは常にリーダーです)、すぐに期限が来るものがない場合は 5 分ごとに未履行のテーブルを読み取ります。
- ホストに 1 つ以上のアプリが設定されている限り、もう設定されていないアプリに対しても、削除が未履行のままなので再試行を続けます。
- ユーザーがその後に同じアプリへ再びプロビジョニングされた場合 (未履行になった時点より新しいプロビジョニングのレコードがある場合) は、未履行の削除を送らずに破棄します。送ってしまうと、後のトランザクションが作成したアカウントを削除してしまうためです。
- `AddAuthagonal` によって登録されます。`AddAuthagonalCore` で構成し、独自のストアを登録するホストは、`AddHostedService<OwedCompensationRetrier>()` でこれを登録します。`IOwedCompensationStore` を登録しないホストは未履行の削除を保持できません。再試行ジョブはただちに停止し、2 回失敗した補償用の DELETE は Error レベルでログに記録されるだけで破棄されるため、アプリ側のアカウントが残り、手作業で削除する必要があります。そのようなホストは `IOwedCompensationStore` を登録してください。

プロビジョニングのアプリが 1 つも設定されていないホストは `OwedCompensations` テーブルを読み取ることがなく、ここで説明した動作は一切見られません。アプリがあった時期の未履行の削除は保存されたままになり、アプリが設定されると再び処理されます。`OwedCompensations` は、既定の[バックアップ](backup-restore#default-tables)のテーブルに含まれています。

### ユーザーがすでに持っていたアプリ {#apps-the-user-already-had}

強制的な再プロビジョニング (`ReprovisionAsync`) は、ユーザーがすでにプロビジョニングのレコードを持っているアプリも含め、すべてのアプリを再実行します。補償は、そのようなアプリには `DELETE` を送らず、`/cancel` だけを送ります。失敗した再プロビジョニングによって、ユーザーが現在持っているアプリのアカウントを奪ってはならないからです。そのため、`/cancel` はそのトランザクションの `/confirm` も元に戻さなければなりません。このトランザクションの実行中に別のトランザクションがそのアプリでユーザーを記録した場合 (同じリクエストが二度送られた場合) も同様です。アプリには `/cancel` が送られ、レコードは残ります。

それ以外の場合、Authagonal がアカウントを知る手段はプロビジョニングのレコードだけです。レコードなしでユーザーを持っていたアプリ (たとえば[移行ツール](migration)で利用者を取り込んだアプリ) は、`/try` に `alreadyExists: true` と答えることでそれを伝えます。そのトランザクションでは、そのアプリはユーザーがすでに持っていたアプリとして扱われます。送られるのは `/cancel` だけで、`DELETE` は即時にも未完了の削除としても送られません。プロビジョニングのレコードは、これまでどおりトランザクションが成功すれば書き込まれ、失敗すれば削除されます。

そのようなアプリも、`/confirm` の時点でアカウントを用意する義務があります。`/confirm` への成功の応答は、`/try` に何と答えたかにかかわらず、アプリが今そのユーザーのアカウントを持っていることを意味します。2 つの呼び出しの間に、同じ人の別のサインインが失敗して、アカウントが削除された可能性があるからです。アカウントがなくなっていることに気付いたアプリは、作り直すか、`/confirm` にエラーで応答します。エラーはトランザクションを失敗させるため、次のサインインで改めて問い合わせが行われます。

### 作成されたユーザーのロールバック {#rollback-of-a-created-user}

ユーザーを作成してからプロビジョニングする各経路は、プロビジョニングが失敗した場合、**共有される 1 つのロールバック**によって元に戻されます。

| 呼び出し元 | 応答 |
|---|---|
| セルフサービス登録 (`POST /api/auth/register`) | `422`、`provisioning_rejected` |
| 管理者による作成 (`POST /api/v1/profile/`) | `422`、`provisioning_rejected` |
| SAML ACS | `400`、`provisioning_rejected` |
| OIDC コールバック | `400`、`provisioning_rejected` |
| SCIM での作成 (`POST /scim/v2/Users`)、クライアントスコープ | SCIM の `400`、`scimType: invalidValue` |
| SCIM、組織スコープ | [組織への受け入れ](#organization-admission)を参照 |

ロールバックは、作成時にそのユーザーのために作られたものをすべて、次の順序で削除します。ユーザーのプロビジョニングのレコード、作成時に設定された SCIM の外部 ID のインデックスのエントリ (設定するのは SCIM での作成だけです)、そしてユーザー自身です。その後でもう一度送られたリクエストには、最初のリクエストの痕跡が何も残っておらず、成功します。各削除はそれぞれ単独で実行され、リクエストのキャンセルトークンでは実行されないため、クライアントが切断してもユーザーが中途半端に削除された状態で残ることはありません。1 つの削除が失敗しても他の削除は止まらず、すべてを試行した後で失敗がまとめてスローされます。そのため、呼び出し元が、実際には行われなかったロールバックを報告することはありません (その場合、表にある応答は送られません)。未履行の削除はロールバックには含まれません。それらは下流のアプリから行うべき削除がまだ残っていることを表しており、ユーザーより長く存続します。

各呼び出し元は、表にあるとおり自分の応答を保ちます。共有されるのは削除の処理だけです。

## 組織への受け入れ {#organization-admission}

組織の[ディレクトリ](scim#organization-scoped-scim)が誰かを `active` なメンバーにするとき、またはその人の閉鎖されたアカウントを再開するときは、最初にすべてのプロビジョニングのアプリに確認します。氏名、ロール、グループの変更、無効化、`DELETE` では確認しません。

これは他のものと同じトランザクションですが、次の違いがあります。

- 設定されたすべてのアプリに確認します。その人をすでに保持しているアプリにも確認します。
- `/try` の `organizationId` は、アカウント自身の値が何であれ、参加する組織です。
- **その組織ですでに数えている人の `/try` は、2 つ目の席を使わずに承認してください。**
- **`/cancel` は、そのトランザクションの `/try` だけでなく `/confirm` も元に戻さなければなりません。** その人をすでに保持していたアプリには `DELETE` は送られません ([ユーザーがすでに持っていたアプリ](#apps-the-user-already-had)を参照)。
- ボディを読み取れない `2xx` の応答は、承認ではなく失敗です。空のボディは承認です。
- 応答の `organizationId` は無視されます。`customAttributes` と `emailVerified` はマージされ、受け入れが失敗した場合は取り除かれます。
- メンバーシップは、すべてのアプリが確認した後に書き込まれます。その書き込みが失敗した場合、アプリには確認の失敗と同じように補償が行われます。

| 結果 | SCIM の応答 |
|---|---|
| アプリが `"approved": false` と応答した | アプリの `reason` を含む `400 invalidValue` |
| それ以外の失敗 | `503`。リクエストは再送できます |

どちらの場合も、誰も受け入れられず、そのリクエストのために作成されたアカウントは削除されます。

**独自のオーケストレーター。** `IProvisioningOrchestrator.ProvisionOrganizationMemberAsync(user, organizationId, commit, ct)` には、`ReprovisionAsync` を実行してから `commit` を実行する既定の実装があります。既存の実装はそのままコンパイルできますが、そのアプリには組織が伝えられず、`commit` が失敗しても席が確保されたままになります。アプリが席を数える場合は、これをオーバーライドしてください。`commit` は、すべてのアプリが合意した後にのみ実行してください。アプリの理由を含む `400` を返すには、`Refused = true` を指定した `ProvisioningException` をスローしてください。それ以外の失敗は `503` です。

## グループコールバック {#group-callbacks}

`ReceiveGroups` を持つアプリは、ディレクトリが組織の [SCIM グループ](scim#groups)に加える変更のたびに確認を受け、拒否することもできます。クライアントスコープのトークンのグループは送られません。呼び出しは `POST {CallbackUrl}/groups/try`、続いて `/groups/confirm` または `/groups/cancel` で、`Authorization: Bearer {ApiKey}` が付きます。

`Design team` の各メンバーにライセンスプールの席を割り当てるデザインツールは、`/groups/try` で次の内容を受け取ります。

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

`change` は `upsert` または `delete` です。グループに `externalId` がない場合は省略されます。削除では、グループのメンバーが `removeMembers` に列挙されます。`/groups/confirm` のボディは同じで、メンバーは書き込まれたとおりになります。`/groups/cancel` のボディは次のとおりです。

```json
{ "transactionId": "a1b2c3d4...", "organizationId": "org_acme" }
```

`/groups/try` への応答:

| ステータス | ボディ | 意味 |
|---|---|---|
| `2xx` | 空、または `{ "approved": true }` | 合意。 |
| `2xx` | `{ "approved": false, "reason": "..." }` | 変更は拒否されます。 |
| `2xx` | `{ "refusedMembers": [{ "userId": "user-id-2", "reason": "No place left" }] }` | これらの人を除いて合意。 |
| `2xx` | 読み取れないボディ | 失敗。 |
| 2xx 以外 | 任意 | 失敗。 |

- 順序は、すべてのアプリの `/groups/try`、次にグループの書き込み、次にすべてのアプリの `/groups/confirm` です。
- 拒否は、ディレクトリに対しては `reason` を含む `400 invalidValue` になります。合意していたアプリには `/groups/cancel` が送られます。
- `refusedMembers` が考慮されるのは、`addMembers` または `removeMembers` にいる人だけです。`PATCH` では残りの変更が行われてから、応答が `400` になります。`POST`、`PUT`、`DELETE` では変更全体が拒否されます。
- 失敗した場合、グループは元のままで、応答は `503` です。ディレクトリはリクエストを再送します。`/groups/cancel` は、そのトランザクションの `/groups/try` または `/groups/confirm` を元に戻さなければなりません。
- アプリに確認している間にグループが変わり、変更がアプリの承認した範囲を超えた場合は、新しい `transactionId` で改めて確認します。3 回繰り返した後の応答は `503` です。
- `/groups/try` は `TryTimeoutSeconds` の間待ちます。確認とキャンセルは 10 秒待ちます。失敗したキャンセルはもう一度だけ送られるため、確定されていないレコードは自身で有効期限切れにしてください。

組織を離れた人や停止された人は、ここには送られません。通知されるのは[組織イベント](organizations#organization-events)の `organization.member.removed` と `organization.member.suspended` だけです。

## カスタムのアプリ解決 {#custom-app-resolution}

ライブラリはアプリの取得元を自動的に選びます。

- `IProvisioningAppStore` が登録されている場合 (Azure Table、AWS、SQL の各プロバイダーはいずれも登録します)、アプリはストア (`StoreProvisioningAppProvider`) から取得され、下記の管理 API で管理されます。
- それ以外の場合は、`ProvisioningApps` 設定セクション (`ConfigProvisioningAppProvider`) から読み込まれます。

たとえばテナントごとになど、別の方法でアプリを解決するには、`AddAuthagonal` の前に独自の `IProvisioningAppProvider` を登録します。ライブラリの既定は、何も登録されていない場合にのみ追加されます。

```csharp
builder.Services.AddSingleton<IProvisioningAppProvider, MyAppProvider>();
builder.Services.AddAuthagonal(builder.Configuration);
```

プロバイダーは、アプリとそのコールバック URL のリストを返します。`TccProvisioningOrchestrator` が、それぞれに対して Try/Confirm/Cancel を呼び出します。

> **`CallbackUrl` は、既定では公開ルーティング可能である必要があります。** Authagonal は、書き込み時と、それに対して行うすべてのリクエストのたびにこれを検証し、ループバック、RFC1918、リンクローカル、`.internal`/`.local` のターゲットを拒否します (プロビジョニングのコールバックは、サーバーが取得する URL だからです)。自社のネットワーク内で動作するプロビジョニングのアプリも、サポートされるデプロイです。それを [`Auth:AllowedInternalTargets`](configuration#outbound-fetches-ssrf-guard) に指定してください。

### 管理 API {#admin-api}

ストアに保持されたアプリは `/api/v1/provisioning/apps` で管理します (ポリシーは `IdentityAdmin` で、すべての変更は監査されます)。

| ルート | 動作 |
|---|---|
| `GET /` | `{ "apps": [{ "appId", "name", "callbackUrl", "hasApiKey", "tryTimeoutSeconds", "receiveGroups" }], "limit": n }`。API キーが返されることは決してなく、返されるのは `hasApiKey` だけです。`limit` はアプリの割り当て上限で、上限がない場合は null です。 |
| `POST /` | 作成します。`name` と `callbackUrl` は必須で、`apiKey`、`tryTimeoutSeconds`、`receiveGroups` (既定値 `false`) は任意です。12 文字の `appId` が生成されます。割り当て上限を超えると `400 provisioning_app_limit` になります。 |
| `PUT /{appId}` | `name`、`callbackUrl`、`tryTimeoutSeconds` を置き換えます (`name` と `callbackUrl` はここでも必須です)。`apiKey` を省略するか null にするとキーは変更されず、空文字列にするとキーが消去されます。`receiveGroups` を省略すると変更されません。未知のアプリには `404 app_not_found` を返します。 |
| `DELETE /{appId}` | `{ "removed": true }`。 |
| `POST /{appId}/test` | 固定のテストユーザー (`test-user`、`test@example.com`) で、10 秒のタイムアウト付きの Try をアプリに送信します。`{ "success", "statusCode", "body" }` を返します (ボディは 1000 文字に切り詰められます)。接続の失敗は、エラーのステータスではなく `success: false, statusCode: 0` を返します。 |

`callbackUrl` は、上で説明したとおり、外部ホスト上の絶対的な `http` または `https` の URL でなければなりません。`tryTimeoutSeconds` は 5 から 300 秒の範囲に丸められます。クライアントが `provisioningApps` に列挙するのは `appId` です。

## プロビジョニング解除 {#deprovisioning}

ユーザーが管理 API で削除された場合 (`DELETE /api/v1/profile/{userId}`) や、クライアントスコープのトークンが SCIM でプロビジョニングを解除した場合 (`DELETE /scim/v2/Users/{id}`。ユーザーを無効化する論理削除) は、Authagonal はそのユーザーがプロビジョニングされていた各アプリに対して 10 秒のタイムアウト付きで `DELETE {CallbackUrl}/users/{userId}` を呼び出し、プロビジョニングのレコードを削除します。これはベストエフォートです。失敗はログに出力されますが、削除を妨げることはありません。もう設定されていないアプリは、警告とともに省略されます。

[組織スコープ](scim#organization-scoped-scim)の SCIM の `DELETE` はアプリを呼び出しません。これはメンバーシップを終了するもので、組織イベント `organization.member.removed` がそれを知らせます。

`IProvisioningOrchestrator` の `ReprovisionAsync` は、ユーザーがすでにプロビジョニングされている場合でも、すべてのアプリに対して Try と Confirm を再実行します。ライブラリがこれを使うのは、パスワードのないアカウントが引き継がれたときです ([ユーザーのアップグレード](user-upgrade)を参照)。単に再ログインしただけで使われることはありません。

## 上流のエンドポイントの実装 {#implementing-the-upstream-endpoints}

### 最小限の例 (Node.js/Express) {#minimal-example-nodejsexpress}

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
