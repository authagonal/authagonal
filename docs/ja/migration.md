---
layout: default
title: 移行
locale: ja
---

# Duende IdentityServer からの移行

`Authagonal.Migration` パッケージは、Duende IdentityServer + SQL Server から Authagonal のストアへの一度限りの移行を行います。同じエンジンを 2 通りの方法で利用できます。

- **ホスト型ランナー** (推奨): Authagonal ホスト内で動作するバックグラウンドサービスで、デプロイ時に一度だけ移行を実行します。クラスターのリーダーシップでゲートされ、起動をブロックしません。
- **CLI**: `tools/Authagonal.Migration.Cli` です。Table Storage をターゲットとして、ローカルやオフラインで実行するためのものです。

SqlClient はこのパッケージにしか含まれないため、移行を行わないホストがこれを引き継ぐことはありません。

## アップグレードの前に：未完了の移行を完了させる {#before-you-upgrade-finish-an-unfinished-migration}

**以前のリリースやビルドの移行実行が停止した場合、または MFA パスが終わる前に失敗した場合は、アップグレードしたサーバーがサインインを受け付ける前に、このリリースの [CLI](#cli) で移行を完了してください。**

- **理由。** その実行が書き込んだユーザーは、MFA がオンでまだ要素がないことがあります。MFA パスが成功するまで、アップグレードしたサーバーはそのようなユーザーに、パスワードの後で新しい設定を案内します。ユーザーが設定を終えると、移行元の認証アプリは二度とインポートされません。
- **ホスト型ランナーではできません。** 既に待ち受けているサーバーのバックグラウンドで動きます（既定では 30 秒後に開始します）。CLI の実行中はオフにしてください。
- **影響を受けるか。** 最後の実際の実行のレポートに `Mfa:` のエラーがある場合、またはその実行が終わらなかった場合は、影響を受けます。確認するには、このリリースの CLI を `--DryRun true` で実行します。`MfaCredentialsCreated` が `0` より大きければ、まだコピーされていない要素があります（移行先にまだいないユーザーの分も数えます）。また、移行元の要素の代わりに独自の要素を既に持つ人は、警告に名前が出ます。

CLI が `0` で終了するまで実行してください。移行先が PII を暗号化しているか Azure Table Storage ではないために CLI で書き込めない場合は、ホスト型ランナーがエラーなく完了するまで、アップグレードしたサーバーにサインインが届かないようにしてください。ランナーには新しい `Migration:Version` を指定してください。v0.22.0 より前のリリースは、パスが失敗していても実行を完了としてマークすることがあり、ランナーは完了済みのバージョンをスキップします。移行先が何であっても、ランナーはそのマーカーを Azure Table Storage に保持するため、`Storage:ConnectionString` か `Storage:TableServiceUri` が必要です。[インストール](installation)に示すように `AddAuthagonal` より前にプロバイダーを登録する SQL や DynamoDB のホストでは、サーバーの構成にいずれかの設定があると、Data Protection のキーリングも Azure Blob Storage に移るため、サインイン済みの人はサインアウトされます。現在サーバーをそのどちらもなしで動かしている場合は、`AddAuthagonalDuendeMigration` にだけ、`Migration` セクションも持つ専用の `IConfiguration` で指定してください。そうすればキーリングは元の場所のままです。

## ホスト型ランナー {#hosted-runner}

`AddAuthagonal` の後に追加します (ストア、シークレットプロバイダー、クラスターのリーダーシップに依存するためです)。

```csharp
builder.Services.AddAuthagonal(builder.Configuration, c => c.UseAzureStorage(blob, table));
builder.Services.AddAuthagonalDuendeMigration(builder.Configuration);

var app = builder.Build();
app.MapAuthagonalEndpoints();
app.MapAuthagonalDuendeMigration();   // GET /admin/migration/status
```

2 つ目の `Map` 呼び出しは必須で、別個に行う必要があります。このパッケージは `Authagonal.Server` を参照しているため、`MapAuthagonalEndpoints` からはこれに到達できないからです。これがないと `GET /admin/migration/status` は 404 を返し、`IdentityAdmin` ポリシーによって拒否された場合と見分けがつきません。その場合、実行時には起動時にその旨を伝える警告がログに出力されます。

`Migration` セクションで設定します。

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

ランナーは次のように動作します。

1. `StartupDelaySeconds` だけ待機します (初期投入サービスが先に完了します。起動がブロックされることはありません)。
2. `Version` に対して、`DryRun` でない `Completed` マーカーがすでに存在する場合はスキップします。
3. クラスターのリーダーになるまで最大 `LeaseWaitMinutes` 待ちます (移行を実行するのは 1 つのポッドだけです)。
4. `Started` マーカーを書き込み、エンジンを実行し、その後レポート付きで `Completed`/`Failed` マーカーを書き込みます。

実行途中でリーダーシップを失うとエンジンはキャンセルされ、新しいリーダーが再実行します。どのパスも冪等なので、これは安全です。進捗は `GET /admin/migration/status` で確認できます (`IdentityAdmin` ポリシーでゲートされます)。

## CLI {#cli}

```bash
docker run authagonal-migration \
  --Source:ConnectionString "Server=sql.example.com;Database=Identity;User Id=...;Password=...;" \
  --Target:ConnectionString "DefaultEndpointsProtocol=https;AccountName=...;AccountKey=...;TableEndpoint=https://..." \
  --DryRun true --UsersMode CreateOnly
```

(イメージ名の後に `--` 区切りは付けません。) ソースから実行する場合:

```bash
dotnet run --project tools/Authagonal.Migration.Cli -- \
  --Source:ConnectionString "Server=...;Database=...;" \
  --Target:ConnectionString "DefaultEndpointsProtocol=https;..." \
  --DryRun true
```

コマンドラインは、何かに接続したり書き込んだりする前に検査されます。ツールが知らない引数、値のないオプション、読み取れない値 (`true` と `false` 以外を与えられたスイッチ、存在しないモード) は報告され、ツールは `1` で終了します。スイッチだけを指定すると `true` を意味し、`--dry-run` は `--DryRun` と同じで、名前と値は大文字小文字を区別しません。`--help` はオプションを一覧表示します。ドライランは移行先に何も書き込まず、テーブルも作成しません。

## 移行される内容 {#what-gets-migrated}

| ソース (SQL Server) | ターゲット | 備考 |
|---|---|---|
| `AspNetUsers` + `AspNetUserClaims` | Users + メール/名前のインデックス | ID はそのまま保持されます。クレームの取り込み: `given_name`→FirstName、`family_name`→LastName、`company`→CompanyName、`org_id`→OrganizationId (xmlsoap の変種も対象)。メールのクレームは破棄され、それ以外はすべてカスタム属性になります。クレームの種類は大文字小文字を区別せずに比較されるため、`Company`、`company`、`COMPANY` は 1 つのクレームとして扱われ、それ以外のクレームの種類も、たとえば `Industry` は、大文字小文字を問わず 1 つのカスタム属性として取り込まれます。クレームはクレームの `Id` の順に読み取られ、同じ種類が複数ある場合は最後の行が優先されます。パスワードハッシュが null (外部 SSO 専用ユーザー) でも問題ありません。ソースの `AspNetUsers` に存在する場合は、`FirstName`、`LastName`、`DateCreated`、`IsBlocked`、`IsDeleted`、`ChangePassword`、`PhoneNumberConfirmed` の各列も取り込まれます (IdentityExpress 形式のスキーマが対象です。これらの列を持たない通常の Duende のスキーマは、従来どおり移行されます)。空でない `FirstName`/`LastName` 列は `given_name`/`family_name` クレームより優先され、ブロックまたは削除されたユーザーは無効な状態で移行され (`IsActive = false`。そのためサインインできません)、`DateCreated` はユーザーの作成日になり (ない場合は移行時刻)、`ChangePassword` は、そのユーザーに最初のパスワードによるサインイン時のパスワード変更を求めるようになり、`PhoneNumberConfirmed` は電話番号と並べて保持されます (後述)。BCrypt、ASP.NET Identity V2、ASP.NET Identity V3 (Microsoft のすべての PRF: HMAC-SHA1、SHA256、SHA512) のハッシュはそのまま検証でき、次回ログイン時にネイティブの PBKDF2 にアップグレードされます。 |
| `AspNetUserLogins` | UserLogins | 移行先で別のユーザーに紐づいているログインは、警告を出してそのままにします。1 つのプロバイダーとキーに移行元の行が複数ある場合は、削除されていないもの、次にブロックされていないもの、次にユーザー ID が最も小さいものが勝ちます |
| `AspNetRoles` + `AspNetUserRoles` | Roles + ユーザーとロールの関連付け | ロール ID→名前のマップによってユーザーへの割り当てを解決します |
| `ApiScopes` + `IdentityResources` | Scopes | 既存の (初期投入された) 名前はスキップされ、スコープのクレームはコピーされます |
| Duende の `Clients` + 子テーブル | Clients | シークレットはダイジェスト長によって `SHA256$`/`SHA512$` のタグが付けられます (それ以外は警告付きで破棄)。失効したシークレットはスキップされます。設定で初期投入されたクライアントが優先されます (スキップ) |
| Duende の `ApiResources` | (平坦化) | オーディエンス → 移行で作成されるクライアント。リソースのクレーム → 移行で作成されるスコープ |
| `SamlProviderConfigurations` | SamlProviders + SsoDomains | `AllowedDomains` の CSV が分割され、SSO ドメインのレコードになります |
| `OidcProviderConfigurations` | OidcProviders + SsoDomains | 同様にドメインを分割します |
| `AspNetUserTokens` (`AuthenticatorKey`、`RecoveryCodes`) | MfaCredentials | TOTP シークレットは base32→保護された形式 (`duende-totp`)、リカバリーコードはハッシュ化されます (`duende-rc-{n}`)。`TwoFactorEnabled` のユーザーのみが対象です。実行が作成するユーザーについては、その行より前に書き込まれます。移行先に既にいて、確認済みの資格情報を 1 つでも持つユーザーはスキップされます |
| Duende の `PersistedGrants` (リフレッシュトークン) | Grants | **標準の Duende からは不可能です**。後述を参照してください。`MigrateRefreshTokens` *と* `SourceGrantKeysAreUnhashed` の両方が必要です。それ以外の場合は警告付きでスキップされ、ユーザーは再ログインします。 |

### パスワード変更、電話番号の確認、クレーム、列の型 {#password-change-phone-confirmation-claims-and-column-types}

以下の `AspNetUsers` の任意の列とクレームは、ソースにある場合に読み取られます。ない場合は、従来どおり移行されます。

- **`ChangePassword` は必須のパスワード変更になります。** `ChangePassword` 列が設定されているユーザー (`bit` 型、または 0 以外が設定を意味する整数型。列がない場合や NULL は未設定として扱われます) は、`PasswordChangeRequired` のフラグが付いた状態で移行されます。このフラグはパスワードが使えなくなるわけではなく、セッションの発行を止めます。ユーザーが最初にパスワードでサインインしたとき、パスワードと、そのユーザーが持っている (または登録しなければならない) MFA の手順を通過した後で、セッションは発行されず、サインインは `403` と `password_change_required`、そして 1 回限り有効な `resetToken` を返します。これは、パスワードを忘れた場合のメールに含まれるものと同じ種類のトークンです。ログインアプリはこの応答を受けて、リセット用のページ (`/reset-password?p=<token>&reason=password_change_required`) に移動し、そのページがユーザーがそこにいる理由を説明します。そこで新しいパスワードを設定するとフラグが解除され、次回以降のサインインは通常どおりになります。ゲートの対象はパスワードによるサインインだけで、SAML、OIDC、パスキーによるサインインは対象外です。[認証 API](auth-api#login) を参照してください。
- **`PhoneNumberConfirmed` も取り込まれます** (`ChangePassword` と同様に読み取られます)。管理 API は、これを `phone` と並べて返します。取得、一覧、検索、メールアドレスによる取得、更新の各応答の `phoneNumberConfirmed` です ([管理 API](admin-api#users) を参照)。トークンと userinfo は変わりません。`phone_number_verified` は出力されません。
- **すべてのクレームの種類は大文字小文字を問いません。`Company` と `Industry` もその例です。** `Company`、`company`、`COMPANY` はいずれもユーザーの会社名を設定します。それ以外のクレームの種類はどれも、大文字小文字を問わず 1 つのカスタム属性になります。`Industry`、`industry`、`INDUSTRY` は 1 つとして取り込まれます (最後に読み取られたクレーム行の表記で保存されます)。
- **読み取れないフラグ列があるとユーザーのパスは失敗します。** `ChangePassword`、`PhoneNumberConfirmed`、`IsBlocked`、`IsDeleted` のいずれかの列が `bit` 型でも整数型でもない場合、フラグが未設定であるかのようにユーザーを移行するのではなく、ユーザーのパスが失敗し、ユーザーは 1 件も書き込まれません。
- **ソースの列の型。** `DateCreated` の型が `datetimeoffset`、`datetime`、`datetime2` のいずれであっても読み取られ (`datetime` と `datetime2` にはオフセットがないため UTC として読み取られます)、大文字小文字を区別する照合順序 (たとえば `Latin1_General_100_CS_AS`) で作成されたソースデータベースも、何も失われることなく移行されます。テストスイートでは、それぞれを 1 件ずつ移行しています。

### 1 つのメールアドレスに 1 人のユーザー {#one-email-address-one-user}

Authagonal はメールアドレス（大文字と小文字を区別せずに比較）ごとに 1 人のユーザーを保持しますが、Duende の移行元には複数人いることがあります。ユーザーのパスはそのアドレスを 1 人に与え、残りはスキップし、両方の ID を挙げた警告を出します。

1. 移行先に既にいるユーザーは、`Upsert` が別のアドレスに移さない限り、アドレスを保持します。
2. `CreateOnly` では移行先に既にある行は書き直されないため、そこで保持していないアドレスを得ることはできません。
3. それ以外の場合、削除されていない移行元の行が削除済みの行に勝ち、次にブロックされていない行がブロックされた行に勝ち、最後に序数順で最も小さい ID が勝ちます。

移行先が拒否した行は、それによって別の行が書き込まれる限り、他の行の後で再試行されます。そのため `Upsert` では、あるユーザーが手放したアドレスは、どちらが先に書かれても、現在の持ち主に届きます。アドレスを交換した 2 人は互いにブロックし合い、両方が報告され、そのまま残ります。

移行先に行がないスキップされたユーザーについては、その ID に紐づくもの（外部ログイン、MFA、リフレッシュトークン）は何も書き込まれず、各パスは除いた分をスキップとして数えます。既に行があるスキップされたユーザーは、その行がそのまま残ります。無効化を含め、移行元がその行について述べる他の内容は適用されませんが、ログイン、要素、リフレッシュトークンはコピーされます。警告にその旨が示されます。スキップされた行はエラーではなく警告です。実行は完了し CLI は `0` で終了するため、レポートの警告を読んでください。アドレスを別の行に与えるには、移行元のメールアドレスを修正し（移行先に保持者が既にいる場合は削除し）、もう一度実行してください。

### 二要素認証のユーザー {#two-factor-users}

`TwoFactorEnabled` は、要素をコピーできるかどうかにかかわらず `MfaEnabled` として引き継がれます。移行されるのは認証アプリのキーとリカバリーコードだけで、二要素認証がオンのユーザーに限ります。ASP.NET Identity は設定ページを最初に開いた時点でキーを作成するため、二要素認証がオフの場合そのキーは一度も検証されていない可能性があり、キーもリカバリーコードもコピーされません。ASP.NET Identity では、認証アプリのキーがない二要素認証は通常、メールや SMS のコードを意味し、コピーするものがありません。そうしたユーザーの MFA をオフにすると、持っていた保護が取り除かれるため、MFA はオンのままになります。次回のサインイン (パスワード、または MFA のチャレンジを行う SAML や OIDC 接続経由) で、クライアントの `MfaPolicy` にかかわらず、セッションを得る前に要素の設定を求められます。それまでは、誰が登録するかは第 1 要素だけで決まります。

実行が作成するユーザーには、行より先に認証アプリのキーとリカバリーコードを書き込むため、すでにサインインを受け付けている移行先にも実行できます。`Upsert` が既存のユーザーの MFA をオンにする場合も同じ順序です。要素を保存できない場合、行は書き込まれず、ユーザーのパスは失敗し、もう一度実行すると完了します。実行がユーザーを読み取っている間に移行元で二要素認証をオンにしたユーザーは、最後の MFA パスが到達するまで、[以前の実行がそのような状態で残した](#before-you-upgrade-finish-an-unfinished-migration)ユーザーと同じく、MFA がオンで要素がないことがあります。

`Upsert` で再実行しても、移行先で MFA がオンで確認済みの要素を持つユーザーの MFA は、ソースの値にかかわらずオフになりません。そのため、そのようなユーザーの移行後にソースで二要素認証をオフにしても反映されません。必要なら移行先でリセットしてください。

**既知の制限: 以前のリリースやビルドが移行したアカウント。** その実行は二要素認証がオフのユーザーのキーとリカバリーコードをコピーし、その `Upsert` 再実行は移行先で登録された要素があっても MFA をオフにすることがありました。このリリースを実行しても、どちらも変わりません。確認対象はソースで `TwoFactorEnabled` が false のユーザーです。対応が必要かどうかは `GET /api/v1/profile/{userId}/mfa` で分かります。

- `enabled` が `false` なのに、`methods` に名前が `(pending)` で終わらない要素がある: 要素が登録されたまま MFA がオフになっており、パスワードだけでサインイン方法を追加できます。
- `methods` に id が `duende-totp` または `duende-rc-{n}` のものがある: ソースのキーまたはリカバリーコードがアカウントに残っており、MFA がオンになると第 2 要素として受け付けられます。

`DELETE /api/v1/profile/{userId}/mfa` はすべての要素を削除し、MFA をオフにして、ユーザーのセッションを終了します。`Required` ポリシーでは次回のサインインで登録し直します。`DELETE /api/v1/profile/{userId}/mfa/{credentialId}` は 1 つだけ削除します。

実行は、MFA がオンで要素がないまま引き継ぐユーザーの数 (完了しなかった要素の設定は要素として数えません) と、最初の 20 件の ID (ID 順) を警告に出すため、事前に本人に知らせたり、リセットしたりできます。

## オプション {#options}

| オプション | 既定値 | 説明 |
|---|---|---|
| `Enabled` | `false` | ホスト型ランナーのマスタースイッチです |
| `DryRun` | `false` | 書き込みを行わずにソースを走査し、完全な検証レポート (ID の文字種/長さ、重複したメールアドレス、テーブル/列の一覧、パスごとの件数) を作成します。ユーザーとログインの件数と衝突の警告は、現状の移行先に対する実際の実行のものと同じですが、例外が 1 つあります。ドライランはインデックスを修復しないため、移行先にいてメールアドレスでインデックスされていないユーザーがアドレスを共有している場合、もう一方を勝者として示すことがあります |
| `Version` | `"1"` | 実行マーカーです。差分の再実行を行うには値を上げます。再実行を妨げるのは、`DryRun` でない `Completed` マーカーだけです |
| `UsersMode` | `CreateOnly` | `CreateOnly` は既存のユーザーをスキップし、`Upsert` は上書きします。**切り替え後に `Upsert` を使ってはいけません**。その後こちらで変わった内容 (パスワード、ロックアウト、無効化、セキュリティスタンプ、プロファイルの項目) をソースの値で上書きします。こちらに確認済みの要素があるユーザーの MFA はオンのままです。[上書きされる内容](#what-an-upsert-rerun-overwrites)。 |
| `MigrateClients` | `true` | OAuth クライアントを移行します。設定で初期投入されたクライアントが常に優先され、既存のクライアントはスキップされます |
| `MigrateRefreshTokens` | `false` | 有効なリフレッシュトークンを含めます。`SourceGrantKeysAreUnhashed` が必要です |
| `SourceGrantKeysAreUnhashed` | `false` | ソースの `PersistedGrants.Key` がハンドルをそのまま保持していることを表明します。独自のグラントストアを持つフォークでのみ true になります |
| `Source:ConnectionString` | *(なし)* | ソースの Duende SQL Server への接続です |
| `MaxDegreeOfParallelism` | `32` | 件数の多いパス (ユーザー、外部ログイン、MFA、リフレッシュトークン) における書き込みの並行数の上限です。小規模なアカウントやスロットリングされやすいアカウントでは下げてください。`1` で完全に逐次実行になります |
| `LeaseWaitMinutes` | `10` | ホスト型ランナー: この時間が経過したら、クラスターのリーダーシップを待つのをあきらめます。後の再起動で再試行されます |
| `StartupDelaySeconds` | `30` | ホスト型ランナー: 開始前の待機時間です。初期投入サービスが完了し、起動がブロックされないようにします |

## 冪等性と差分の再実行 {#idempotency--delta-sweeps}

どのパスも冪等 (存在すればスキップ、MFA の ID は決定的) なので、移行は安全に再実行できます。ユーザーの行を書き込んでからメールのインデックスを書き込むまでの間に実行が停止すると、そのユーザーは次の実行がインデックスするまで、メールアドレスで検索できません。切り替えの数日前に実行し、切り替えの直前に `Version` を上げて最終的な差分の再実行を行い、その間に登録されたユーザーを取り込んでください。既存のレコードはスキップされ (`Upsert` の場合は更新され)、重複することはありません。

移行は一度に 1 つだけ実行してください。ホスト型ランナーと CLI を同時に実行したり、CLI を 2 つ同時に実行したりしないでください。別の実行がユーザーの行をたった今書き込んだと気付いた実行は、そのユーザーのために自分が書き込んだ要素を取り消しますが、それは別の実行の要素でもあります。その実行の MFA パスが再びコピーしますが、ユーザーのパスが失敗した場合、そのユーザーは MFA がオンで要素がないまま残ります。

### `Upsert` の再実行で上書きされる内容 {#what-an-upsert-rerun-overwrites}

移行先に既にいるユーザーについては、`Upsert` の再実行はユーザーのレコードを移行元から作ったものに置き換えます。何もマージされないため、その後こちらで変更した内容は失われます。

- **パスワード**：移行元のハッシュになります。こちらで設定や再設定したパスワードは消え、移行元にパスワードがないユーザーにはパスワードがなくなります。アドレスの確認を待っているパスワードやクレームの変更は破棄されます。
- **セキュリティスタンプ**：移行元の値、移行元にない場合は新しい値になります。
- **ロックアウトと失敗回数**：ロックアウトの終了時刻、ロックアウトの適用有無、サインイン失敗回数は移行元の値になるため、こちらでかけたロックアウトは解除されます。
- **無効化は取り消されます**：移行元でそのユーザーに `IsBlocked` か `IsDeleted` が立っていない限り、ユーザーは有効になります。
- **SCIM による削除は取り消されます**：削除の印が消え、外部 ID と、ユーザーを作成した SCIM クライアントの記録も消えるため、そのクライアントはテナント全体の SCIM エンドポイントでそのユーザーを参照できなくなります。
- **メールとその確認**：移行元のアドレスと `EmailConfirmed` になります。ディレクトリによる[変更されたアドレス](scim#a-change-of-address)の証明を待っているアカウントは、移行元が最後に証明されたアドレスを持っている場合を除き、引き続き待ちます。
- **プロフィール項目**：名、姓、会社、組織 ID、カスタム属性は移行元の列とクレームの内容になるため、こちらで追加したカスタム属性は削除されます。電話番号とその確認、パスワード変更の要求も移行元の値です。ロケールと最終サインイン時刻は消去され、作成日は移行元の `DateCreated`、なければ実行時刻になります。
- **ロール**：移行元の `AspNetUserRoles` の内容になります。こちらで付与したロールは外れ、こちらで外したロールは戻ります。
- **MFA のリセットは取り消されます**: 移行元で二要素認証がオンで、リセット後にこちらで要素を何も登録していないユーザーには、移行元の認証アプリのキーとリカバリーコードが再び書き込まれ、MFA がオンになります。こちらで使用済みのリカバリーコードも再び使えるようになります。

こちらで確認済みの要素を持つユーザーの MFA はオンのまま、こちらで追加した外部ログインは残り、実行は組織のメンバーシップを書き込みません。

そのようなリセット後の `CreateOnly` の再実行でも、これらの要素は書き戻されますが、MFA はオフのままになり、その後の認証アプリの設定には `409` が返ります。削除するには、ユーザーをもう一度リセットしてください。

こちらで削除したユーザーは移行先にもういないため、どちらのモードで再実行しても、再び作成されます。

**本番稼働後は移行を再実行しないでください。** どうしても必要な場合は、こちらで無効化や削除したユーザーを先に移行元で止めてください。移行元に該当の列があれば `IsBlocked` か `IsDeleted` を設定するか、移行元から除きます。除いた場合、こちらのレコードはそのまま残ります。

## 移行されない内容 {#what-is-not-migrated}

- **標準の Duende からの有効なリフレッシュトークン。** Duende の `DefaultGrantStore` はリフレッシュトークンのハンドルを永続化しません。`PersistedGrants.Key` には `base64(SHA-256(handle + ":" + grantType))` が格納され、提示されたハンドルは検索時に再度ハッシュ化されます。したがってハンドルはソースデータベースから復元できず、移行した行は永久に引き換えられないものになります。これは移行しないよりも悪い結果です。レポートはそれらを作成済みとして数え、不具合は切り替え後の最初のトークンリフレッシュで初めて表面化するからです。1 回の再ログインを前提に切り替えを計画するか、移行期間中は両方を読み取るシムを動かしてください。`SourceGrantKeysAreUnhashed` は、グラントストアがハンドルをそのまま永続化するフォークのためだけに存在します。そのようなフォークでは、`PersistedGrants.Data` を Duende の `RefreshToken` の形から `RefreshTokenData` に変換する作業もフォーク側の責任になります。
- **SCIM トークンとグループ**、**ユーザーのプロビジョニング情報**: Duende に相当するものがないため、空の状態から始まります。移行した利用者をアプリがすでに持っている場合、アプリはその利用者の `/try` に `alreadyExists: true` と答える必要があります。そうしないと、最初のプロビジョニングが失敗したときにアプリのアカウントが削除されます ([ユーザーがすでに持っていたアプリ](provisioning#apps-the-user-already-had)を参照)。
- **署名鍵**: 自動化されていません。切り替えをまたいで既存のトークンを有効なままにするには、切り替えの直前に Duende から RSA 署名鍵をエクスポートし、`SigningKeys` テーブルにインポートしてください。

## 切り替えの手順 {#cutover-strategy}

以前の移行の実行が終わらなかったデプロイメントをアップグレードしますか。先に[アップグレードの前に](#before-you-upgrade-finish-an-unfinished-migration)を読んでください。

1. 無効な状態でデプロイします (`Enabled=false`)。
2. `Enabled=true, DryRun=true` → 再起動 → `/admin/migration/status` でレポートを確認します。
3. `DryRun=false` → 再起動 → マーカーが `Completed` であることを確認し、ログインを抜き取りで確認します。
4. 最終的な差分の再実行のために `Version` を上げ、その後クライアント/BFF の接続先を Authagonal に切り替えます。**1 回の強制再ログインが発生することを想定してください**。前述を参照してください。
5. 監視します。ロールバック = 手を付けていない Duende のデプロイに接続先を戻します。

## NDJSON によるユーザーのインポート {#ndjson-user-import}

同じ `Authagonal.Migration` パッケージに含まれる、2 つ目の独立したインポート元です。稼働中のデータベース接続ではなくフラットな NDJSON ファイル (1 行に 1 つの JSON オブジェクト) を使い、対象はユーザーだけで、クライアント、ロール、スコープ、フェデレーションの設定は含みません。レガシーアプリ独自のユーザーテーブル (手作りの ASP.NET Identity ストア、bcrypt 形式でエクスポートした Rails/Devise のテーブル、scrypt を使う Node アプリなど) を移行するためのもので、ユーザーは古いパスワードでそのままログインでき、次回ログインに成功した時点でパスワードが透過的にネイティブの PBKDF2 に再ハッシュされます。これは上記の Duende インポーターが依存しているのと同じ遅延再ハッシュの経路です。

### レコードのスキーマ {#record-schema}

1 行に 1 つの JSON オブジェクトです。必須フィールドは `email` だけで、それ以外のフィールドはすべて任意です。`--AllowUnknownFields true` を渡さない限り、**未知のトップレベルフィールドがあるとその行は失敗します** (既定では厳格です)。

| フィールド | 型 | 備考 |
|---|---|---|
| `email` | string | 必須です。メールアドレスとして妥当な形式でなければなりません。大文字小文字を区別しない重複判定のキーです。 |
| `username` | string | `AuthUser` に専用の列はなく、`CustomAttributes["username"]` に保存されます。 |
| `givenName` | string | → `AuthUser.FirstName` |
| `familyName` | string | → `AuthUser.LastName` |
| `displayName` | string | 専用の列はなく、`CustomAttributes["displayName"]` に保存されます。 |
| `emailVerified` | bool | → `AuthUser.EmailConfirmed`。存在しない場合の既定値は `false` です。 |
| `passwordHash` | string | → `AuthUser.PasswordHash`。**そのまま**保存されます。ログイン時に `PasswordHasher` が認識する形式 (bcrypt の `$2a$`/`$2b$`/`$2x$`/`$2y$`、ASP.NET Identity V3、scrypt の `$s2$`) であれば、そのまま検証でき、そこからネイティブの PBKDF2 にアップグレードされます。空でないこと以外は検査されず、不正な形式のハッシュはログイン時に検証に失敗するだけです。これは移行以外の場合と同じです。SSO 専用 / パスワードレスのユーザーでは省略してください。 |
| `roles` | string[] | → `AuthUser.Roles` |
| `organizationId` | string | → `AuthUser.OrganizationId` |
| `attributes` | object (string→string) | `AuthUser.CustomAttributes` にマージされます |
| `phoneNumber` | string | → `AuthUser.Phone` |
| `disabled` | bool | → `AuthUser.IsActive = !disabled`。存在しない場合の既定は有効です。既存のアカウントを無効にすると、そのアカウントにメールで送られたリンクも無効になります。後述を参照してください。 |
| `createdAt` | string (ISO 8601) | → `AuthUser.CreatedAt`。存在しない場合の既定はインポート時刻です。 |
| `externalId` | string | → `AuthUser.ExternalId`。Duende インポーターがソースデータベースのユーザー ID を入れるのと同じフィールドです。 |

`--OnDuplicate update` が有効なアカウントを無効にすると (`"disabled": true`)、そのアカウントにメールで送られた
パスワードリセット、招待、メール確認のリンクは使えなくなり、アカウントを再び有効にしても使えないままです。
インポートはアカウントに新しいセキュリティスタンプを設定し、リセットと招待のグラントを削除します。同じレコードを
もう一度インポートしても、どちらも変わりません。終了するのはリンクだけです。管理者による無効化とは異なり、
インポートはリフレッシュトークンなど、アカウントの他のグラントを失効させません。

ファイルの例 (5 行):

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

ターゲット (Azure Table Storage) と PII の平文に関するゲートは、上記の Duende CLI と同じです。このインポート元は、ホストに登録された `IFieldCipher`/`IIndexTokenizer` を介さずに `AuthUser` の行を Table Storage に直接書き込みます。そのため、ターゲットにどちらも設定されていないことを `--AllowPlaintextPii true` で確認しない限り、実行を拒否します (あるいは、`NdjsonUserImportEngine` をホスト自身の DI コンテナに組み込めば、それらの拡張点が解決されます)。Duende CLI とは異なり、`--AllowPlaintextSecrets` のゲートはありません。このインポート元は MFA の TOTP シードや OAuth クライアントシークレットを書き込むことはなく、書き込むのはユーザープロファイルのフィールドと、そのまま保存されるパスワードハッシュだけです。

### オプション {#options-1}

| オプション | 既定値 | 説明 |
|---|---|---|
| `--Input` | *(必須)* | NDJSON ファイルのパス |
| `--Target:ConnectionString` | *(必須)* | Azure Table Storage の接続文字列 |
| `--DryRun` | `false` | すべての行を解析して検証し、ターゲットに対して重複を判定し、完全なレポートを作成します。書き込みは行いません |
| `--OnDuplicate` | `skip` | メールアドレス (大文字小文字を区別しない) が既存のユーザーとすでに一致する行の扱いです。`skip` (手を付けない。冪等)、`update` (その行に存在するフィールドを既存のユーザーにマージ)、`fail` (実行をただちに中止) のいずれかです |
| `--BatchSize` | `500` | 進捗のログ行を出力する間隔の行数です。書き込みをまとめる仕組みではありません。`IUserStore` には一括処理の API がないため、インポートや更新はいずれも 1 回のストア呼び出しのままです |
| `--AllowUnknownFields` | `false` | 上記のスキーマにないトップレベルの JSON プロパティがあっても、行を失敗させずに受け付けて無視します |
| `--ContinueOnError` | `false` | 1 行以上の解析や検証に失敗しても終了コード 0 で終了します。`--OnDuplicate fail` には適用されず、そちらはこのフラグにかかわらず常に実行を中止します |

### サマリー出力と終了コード {#summary-output--exit-codes}

レポートは JSON で出力されます。`TotalLines`、`Imported`、`Updated`、`Skipped`、`Failed`、そして最初の 20 件の `Failures` (`LineNumber` + `Reason`) です。空行はどこにも数えられません。終了コード:

- `0`: 成功 (または `--ContinueOnError true` で 1 行以上が失敗した場合)
- `1`: 1 行以上の解析または検証に失敗し、かつ `--ContinueOnError` が設定されていない
- `2`: 実行が中止された (`--OnDuplicate fail` が既存のメールアドレスに一致した)

必須オプションの欠落や、ツールが理解できない引数がある場合も、何かに接続する前に `1` で終了します。

### 冪等性 {#idempotency}

既定の `--OnDuplicate skip` では、変更していないファイルで再実行すると、2 回目は何も起こりません。メールアドレスがすでに存在する行はすべてスキップとして数えられ、何も書き込まれません。`update` も安全に再実行できます (常に同じフィールドを適用し直します)。`fail` は、既存のアカウントと黙って衝突してはならない一度限りのインポートのためのものです。

### インポートされない内容 {#what-is-not-imported}

- **ロール、スコープ、OAuth クライアント、フェデレーションの設定。** このインポート元はユーザーだけが対象です。それらも必要な場合は上記の Duende インポーターを参照してください。
- **MFA の資格情報、外部ログイン。** スキーマに含まれていません。インポート後に、標準の MFA のセットアップ / SSO フローを通じて追加してください。
