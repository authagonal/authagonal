---
layout: default
title: SCIM 2.0 プロビジョニング
nav_order: 13
locale: ja
---

# SCIM 2.0 プロビジョニング

Authagonal は、Microsoft Entra ID、Okta、OneLogin などのエンタープライズ ID プロバイダーからユーザーを自動的にプロビジョニングするための SCIM 2.0 (System for Cross-domain Identity Management) をサポートしています。

## 概要 {#overview}

SCIM はインバウンドのプロビジョニングプロトコルです。ID プロバイダーがユーザーとグループの変更を Authagonal にプッシュします。これは、ユーザーを下流のアプリケーションにプッシュする既存の TCC (Try-Confirm-Cancel) アウトバウンドプロビジョニングを補完するものです。

**サポートされている操作:**
- ユーザーの CRUD (作成、読み取り、更新、および削除: 論理的な無効化、または[組織スコープ](#organization-scoped-scim)では組織からの削除)
- メンバー管理を含むグループの CRUD
- フィルタリング (`userName`、`externalId`、`displayName` に対する `eq` と `co` 演算子)
- ページング: ユーザーとグループの両方でカーソルベース (`cursor`/`nextCursor`)。グループと組織スコープのユーザーでは `startIndex` も引き続き受け付けますが、公開はしていません
- 部分更新のための PATCH (`active=false` による無効化を含む)
- トークン発行時に解決されるグループからロールへのマッピング

**サポートされていないもの:** 一括操作、ソート、ETag、SCIM によるパスワード管理。

トークンはその SCIM クライアントにスコープされます。あるクライアントが作成したユーザーやグループは、他のすべてのクライアントからは見えません (404)。[組織スコープ](#organization-scoped-scim)の資格情報は、代わりに 1 つの組織にスコープされます。

## SCIM トークンの生成 {#generating-a-scim-token}

SCIM エンドポイントは静的なベアラートークン、または[外部発行者](#external-issuers)のトークンで認証されます。トークンは管理 API で生成します。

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

レスポンスには生のトークンが **1 回だけ**含まれます。トークンは SHA-256 ハッシュとして保存され、後から復元することはできないため、安全に保管してください。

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

有効期限のないトークンにするには、`expiresInDays` を省略します (または `0` を渡します)。

### コネクターのユーザーに組織のタグを付ける {#tagging-a-connectors-users-with-an-organization}

`organizationId` はオプションです。設定すると、そのトークンを通じてプロビジョニングされるすべてのユーザーにその `OrganizationId` が書き込まれ、ユーザーのトークンには `org_id` クレームとして出力されます。SCIM には、コネクターが自分がどの顧客のデータを同期しているかを伝える手段がありません。コアの SCIM は組織の属性を定義しておらず、エンタープライズ拡張は実装されていないからです (後述の *スキーマのサポート* を参照)。これを資格情報に結び付けることで、顧客ごとに OAuth クライアントを用意しなくてもこの問題を解決できます。

省略するとユーザーにはタグが付きません。この機能ができる前は、すべてのトークンがそのように動作していました。クライアント ID から何かが導き出されることはありません。

ルールは 2 つです。

- **作成時のみ。** 後で別のタグが付いたトークンを通じて同期しても、既存のアカウントのタグが付け替えられることはありません。
- **プロビジョニングより先に適用されます。** TCC の `/try` レスポンスは、まだ空の組織だけを埋めます ([プロビジョニング](provisioning.md) を参照)。そのため、資格情報への明示的な結び付けが優先されます。また `/try` のペイロードは結び付けられた値を運ぶので、下流のアプリは同期がどの顧客からのものかを知ることができます。

`organizationId` が既存の [組織](organizations) を指している場合、作成時にはその組織の `active` メンバーシップ (ロールなし) も書き込まれ、`scim.organization_member_added` が監査されます。そのため、そのユーザーが組織のメンバーシップによる制限でトークンを拒否されることはありません。どの組織も指していない ID は、単なる `org_id` タグのままです。組織機能ができる前に発行されたトークンもそのように動作します。タグと同様、メンバーシップも作成時にのみ書き込まれます。

> **タグ付けは分離ではありません。** 所有権はトークンごとではなく**クライアント**ごとに適用されます。同じクライアントに対して発行された 2 つのトークンは、シークレットが 2 つある 1 つの ID であり、どちらも他方が作成したものを読み取り、名前を変更し、無効化し、削除できます。1 つの当事者がすべてを保持する場合はそれで問題ありません。互いに信頼しないコネクターがそれぞれ自分のトークンを保持する場合は、それぞれに 1 つずつクライアントを割り当て、トークンはクライアントスコープのままにしてください。[組織スコープ](#organization-scoped-scim)のトークンがコネクターを分離するのは、それぞれが別の組織に属する場合だけです。同じ組織の 2 つのトークンは、どのクライアントに対して発行されていても、すべてのメンバーとグループを共有します。

### コネクターが作成できる ID の範囲を制限する {#bounding-which-identities-a-connector-may-create}

`allowedEmailDomains` は、SCIM の資格情報が**どの**ユーザーをプロビジョニングできるかを制御する唯一の手段です。必ず設定してください。

省略すると制限のないトークンになり、その「制限なし」は見た目以上に広い範囲です。クライアントスコープのトークンが作成するユーザーは `EmailConfirmed = true` で書き込まれる (そのアドレスはその時点から証明済みとして扱われる) ため、制限のないコネクターは `ceo@some-other-company.example` を確認済みのアカウントとして作成できてしまいます。後で本当の所有者がフェデレーションでサインインすると、既存の外部ログインを持たないレコードは拒否されずに引き継がれるため、そのサインインはそのアカウントに結び付きます。さらに、`ScimProvisionedByClientId` には作成したコネクターの名前が残ったままなので、そのコネクターはオブジェクトの完全な所有権を持ち続けます。プロファイルを読み取り、`userName` を変更し、無効化し (これによりすべてのグラントが失効します)、あるいは削除できます。削除するとユーザーのパスキーとグループのメンバーシップが消去され、行はトゥームストーン化されるため、そのドメインの正当なコネクターはあらゆる操作で 404 を受け取ることになります。

このフィールドを省略したトークンは、発行時に、そのトークン ID を示した警告をログに出力します。

ドメインはそのまま指定してください (`@acme.example` やメールアドレスではなく `acme.example`)。決して一致し得ない値は、保存されずに拒否されます。何も許可しない制限は、構成を誤ったコネクターと見分けがつかないからです。

オペレーターは構成で制限を設定することもできます。

```json
{
  "Scim": {
    "Clients": {
      "your-client-id": { "AllowedEmailDomains": ["acme.example"] }
    }
  }
}
```

両者は**共通部分**がとられ、どちらかのソースのリストが空であれば「そのソースからの制限はない」ことを意味します。つまり、両方が空なら制限なし、どちらか一方だけが設定されていればそれ単独で適用され、両方が設定されていれば両方に含まれるドメインだけが許可されます。トークンの発行によってオペレーターが構成した制限を狭めることはできますが、広げることは決してできません。
両方が設定されていて共通するドメインがない場合、そのトークンはどのアドレスも許可せず、そのようなトークンの発行は `400 invalid_request` で拒否されます。(構成された制限が変更された後、それ以前に発行されたトークンがすべてのアドレスで拒否されるのは、そのトークン自身の制限があり、かつ新しい制限と共通するドメインがない場合に限ります。それ以外の場合は引き続き使用でき、両方の制限が許可するドメイン、または片方だけが設定されているときはその制限のドメインが対象になります。)

作成、`PUT`、`PATCH` のいずれでも同じように適用されるため、名前の変更によって、資格情報がプロビジョニングを許可されていないドメインにアカウントを移すことはできません。

### トークンの一覧表示 {#listing-tokens}

```http
GET /api/v1/scim/tokens?clientId=your-client-id
Authorization: Bearer {admin-token}
```

### トークンの失効 {#revoking-a-token}

```http
DELETE /api/v1/scim/tokens/{tokenId}?clientId=your-client-id
Authorization: Bearer {admin-token}
```

## ID プロバイダーの構成 {#configuring-your-identity-provider}

### テナント URL {#tenant-url}

```
https://your-authagonal-instance/scim/v2
```

### 認証 {#authentication}

上で生成したトークンを使って **OAuth Bearer Token** を使用するか、ID プロバイダー自身のトークンを受け付けてください ([外部発行者](#external-issuers))。

### Microsoft Entra ID {#microsoft-entra-id}

1. Azure portal で、**Enterprise Applications** > 対象のアプリ > **Provisioning** に移動します
2. Provisioning Mode を **Automatic** に設定します
3. Tenant URL に `https://your-instance/scim/v2` を入力します
4. Secret Token に、生成手順で得た生のトークンを入力します
5. **Test Connection** をクリックして確認します
6. 属性のマッピングを構成します (後述)

### Okta {#okta}

1. Okta 管理コンソールで、**Applications** > 対象のアプリ > **Provisioning** に移動します
2. **SCIM connector** を有効にします
3. Base URL に `https://your-instance/scim/v2` を設定します
4. Authentication Mode に **HTTP Header** を設定します
5. ベアラートークンを入力します

### OneLogin {#onelogin}

1. OneLogin の管理画面で、**Applications** > 対象のアプリ > **Provisioning** に移動します
2. プロビジョニングを有効にします
3. SCIM Base URL に `https://your-instance/scim/v2` を設定します
4. SCIM Bearer Token を設定します

## SCIM エンドポイント {#scim-endpoints}

| メソッド | パス | 説明 |
|--------|------|-------------|
| GET | `/scim/v2/Users` | ユーザーの一覧表示/フィルタリング |
| GET | `/scim/v2/Users/{id}` | ユーザーの取得 |
| POST | `/scim/v2/Users` | ユーザーの作成 |
| PUT | `/scim/v2/Users/{id}` | ユーザーの置換 |
| PATCH | `/scim/v2/Users/{id}` | 部分更新 |
| DELETE | `/scim/v2/Users/{id}` | トゥームストーン化 (無効化し、以降の GET は 404)。組織スコープでは、メンバーを削除します |
| GET | `/scim/v2/Groups` | グループの一覧表示/フィルタリング |
| GET | `/scim/v2/Groups/{id}` | グループの取得 |
| POST | `/scim/v2/Groups` | グループの作成 |
| PUT | `/scim/v2/Groups/{id}` | グループの置換 |
| PATCH | `/scim/v2/Groups/{id}` | メンバーの追加/削除 |
| DELETE | `/scim/v2/Groups/{id}` | グループの削除 |
| GET | `/scim/v2/ServiceProviderConfig` | 機能 |
| GET | `/scim/v2/Schemas` | スキーマ定義 |
| GET | `/scim/v2/ResourceTypes` | リソースタイプ |

独自のパスを付け加える ID プロバイダーのために、すべてのエンドポイントは `/v2` セグメントなし (例: `/scim/Users`) でもマッピングされています。ディスカバリーエンドポイント (`ServiceProviderConfig`、`Schemas`、`ResourceTypes`、および ServiceProviderConfig を返すベース URL の `/scim/` と `/scim/v2/`) は匿名でアクセスできます。それ以外はすべて SCIM のベアラートークンが必要です。

ユーザーとグループのエンドポイントは、SCIM クライアントごと (組織スコープでは組織ごと) に 1 分あたり 200 リクエストにレート制限されています。超過したリクエストには、ステータス `429` の SCIM エラーが返されます。

## 属性のマッピング {#attribute-mapping}

### ユーザーの属性 {#user-attributes}

| SCIM 属性 | Authagonal のフィールド |
|---------------|------------------|
| `userName` | `Email` |
| `name.givenName` | `FirstName` |
| `name.familyName` | `LastName` |
| `displayName` | `FirstName LastName` |
| `emails[type eq "work"].value` | `Email` |
| `active` | `IsActive` |
| `externalId` | `ExternalId` |
| `preferredLanguage` (なければ `locale`) | `Locale` |

### グループの属性 {#group-attributes}

| SCIM 属性 | Authagonal のフィールド |
|---------------|------------------|
| `displayName` | `DisplayName` |
| `externalId` | `ExternalId` |
| `members` | `MemberUserIds` |

### スキーマのサポート {#schema-support}

コアの SCIM 2.0 の `User` と `Group` (RFC 7643) のみです。上の表がサポートされている属性のすべてです。

**エンタープライズユーザー拡張は実装されていない**ため、`employeeNumber`、`costCenter`、`organization`、`division`、`department`、`manager` は、作成、置換、PATCH のいずれでも、保存されずに受け付けたうえで無視されます。Entra と Okta は既定の属性マッピングでこれらのいくつかをマッピングしているため、この扱いにより、標準のコネクターからそれらを取り除かなくても済みます。(0.27.0 より前は、これらを 1 つでも含む PATCH は `400 invalidPath` で丸ごと拒否されていました。そのため、作成は成功するのに増分同期はすべて失敗し、無関係な属性のせいで `active: false` によるプロビジョニング解除が実行されずに残ることがありました。)

この緩和は限定的です。`name.givenNam` のような綴りを誤ったコアのパスには引き続き `400` が返され、読み取り専用の属性 (`id`、`meta`、`groups`) は `mutability` による拒否のままです。

`path` のない PATCH 操作は、その `value` に含まれる上記のすべての属性を適用します。`emails` (`userName` がない場合)、`displayName` (`name.givenName` も `name.familyName` もない場合)、`name.givenName` の形で書かれた名前も対象です。そのような値に含まれるその他のコア属性は保存されずに除外され、値の残りは適用されます。 `path` のない `add` では、`emails` のエントリは、プライマリであるか、タイプが `work` であるか、タイプがない場合にのみアカウントのアドレスを変更します。それ以外のアドレスはアカウントのアドレスを変更しません。アドレスを示さない `emails` の値 (空の文字列や配列、または `value` がないか、`null` か空であるエントリ) はアドレスを変更せず、操作の残りは適用されます。文字列属性 (`userName`、`externalId`、名前の各部分、`displayName`、`preferredLanguage`、`locale`) に文字列でない値を指定した場合、文字列でも配列でもない `emails`、オブジェクトでない `emails` のエントリ、`value` が別の型である `emails` のエントリは、`path` の有無にかかわらず 400 `invalidValue` で拒否されます。`null` は扱いが異なります。`emails` や文字列属性の `null` は、`path` のない操作では無視され、`path` でその属性を指定した場合は 400 で拒否されます。`active` に `null` を指定した場合は、どちらの形でも 400 で拒否されます。グループの `members` を変更するのは、`path` でそれを指定した操作だけです。その場合、オブジェクトでないエントリは 400 `invalidValue` で拒否されます。

エンタープライズ拡張の `organization` 属性は、ユーザーの `org_id` には**なりません**。その値は顧客自身の ID プロバイダーが主張するものである一方、前述の資格情報への結び付けはオペレーターが設定するものだからです。代わりにトークンの `organizationId` を使ってください。

## 動作の詳細 {#behavior-details}

ここで説明するユーザーの作成と無効化は、クライアントスコープのトークンのものです。もう一方の種類については、[組織スコープの SCIM](#organization-scoped-scim) を参照してください。

### ユーザーの作成 {#user-creation}
- SCIM でプロビジョニングされたユーザーは `EmailConfirmed = true` で作成されます (SSO のみで、パスワードはありません)。
- `ScimProvisionedByClientId` フィールドは、どの SCIM クライアントがユーザーを作成したかを記録します。
- クライアントに `ProvisioningApps` が構成されている場合は、TCC プロビジョニングが自動的に開始されます。プロビジョニングがユーザーを拒否した場合、SCIM による作成はロールバックされ、レスポンスは `scimType: invalidValue` と固定のメッセージを持つ SCIM の `400` になります (下流アプリ自身のテキストは、意図的に SCIM クライアントには返しません)。
- `userName` または `externalId` が既に存在するユーザーを作成しようとすると、SCIM の `409` 競合が返されます。PUT または PATCH によるメールアドレスの変更も、同じように競合がチェックされます。
- `externalId` のインデックスはアカウントの後に書き込まれます。その間で停止したリクエストは、もう一度送ると完了します。`PUT` と `PATCH` は通常どおり、`POST` は `userName` について引き続き `409` を返しますが完了します。確認からその書き込みまでの間に別のアカウントがその `externalId` を取得した場合、応答は `409` で、グラントの取り消し、フックの実行、監査エントリの書き込みより前に、アカウントは元の状態に戻されます。アカウントが無効化された状態になる `PUT` または `PATCH` は、すでに無効化されていた場合でも、そのグラントを取り消します。`externalId eq` でフィルターした `GET` は、このインデックスとアカウントが一致する場合にのみ結果を返します。SCIM 以外（移行の再実行など）がアカウントの `externalId` を変更した場合は、新しい値を送る `PUT` か任意の `PATCH` がインデックスを書き込むまで、古い値でも新しい値でも何も見つかりません。

### ユーザーの無効化 {#user-deactivation}
- `DELETE /scim/v2/Users/{id}` はリソースを**トゥームストーン化**します。ユーザーを無効化し、ローカルのレコードは保持したまま、`ScimDeletedAt` を記録します。RFC 7644 §3.6 が要求するとおり (「the service provider MUST return a 404 for all operations associated with the previously deleted resource」)、その後の `GET /scim/v2/Users/{id}` は **404** を返します。リソースを読み戻して `active: false` を期待する方法でプロビジョニング解除を確認しないでください。読み取りは 404 になり、それが成功を意味します。
- 再雇用された人を再作成できるよう、レコードは消去されずに保持されます。トゥームストーンは新しいリソースが必要とする `userName`/`externalId` を解放し、ローカルのアカウント、その監査履歴、グループのメンバーシップは残ります。
- `active = false` の `PATCH` でもユーザーは無効化されます。
- 無効化されたユーザーは、パスワード、SAML、OIDC のいずれでもログインできません。
- 無効化されると、すべてのグラント (リフレッシュトークン、セッション) が失効します。
- 下流アプリのプロビジョニング解除は `DELETE` によってのみ開始されます。`PATCH` による無効化はグラントを失効させますが、下流アプリには手を付けません。
- アカウント自体を削除すると (管理 API、パージ)、そのアカウントに結び付いた `externalId` インデックスの行も削除されるため、その `externalId` は再び使用できます。

### フィルタリング {#filtering}
RFC 7644 §3.4.2.2 のフィルター文法全体がサポートされています。

**演算子:** `eq`、`ne`、`co`、`sw`、`ew`、`gt`、`ge`、`lt`、`le`、`pr` (存在)。
**論理演算子:** `and`、`or`、`not (...)`、および括弧によるグループ化。`and` は `or` より強く結合します。
**パス:** サブ属性 (`name.givenName`)、複数値の属性 (`emails.value`)、値パス (`emails[type eq "work"].value`)、URN プレフィックス付きの名前 (`urn:ietf:params:scim:schemas:core:2.0:User:userName`)。

```
userName eq "user@example.com"
userName sw "sales-" and active eq true
emails[type eq "work"].value co "@acme.com"
not (title pr)
meta.lastModified gt "2026-01-01T00:00:00Z"
```

意味論は RFC に従います。文字列の比較は大文字と小文字を区別せず、複数値の属性はいずれかの要素が一致すれば一致し、存在しない属性に対する比較は `ne` を除いてすべて偽になります。有効な SCIM フィルターでない入力は、`400` と `scimType: invalidFilter` で、問題点を示したうえで拒否されます。

**パフォーマンス。** `userName eq` と `externalId eq` (Entra と Okta が作成や更新の前に毎回発行する検索) は、一覧のスキャンではなくインデックスによるポイント検索で解決されるため、ユーザー数がいくら多くても高速なままです。それ以外のフィルターは、クライアントのユーザーをページングしながら、範囲を限定して評価されます。ユーザーの PII は保存時に暗号化されており、ブラインドインデックスを通じてしか検索できないため、より複雑な条件はストレージ側に押し下げられないからです。カーソルによるページングでは、`nextCursor` が存在する間 `totalResults` は**省略され**、`nextCursor` がなくなった時点で正確な合計になります。「ページング」を参照してください。

### ページング {#pagination}
ユーザーの一覧は**カーソルによるページング**を使います。`GET /scim/v2/Users` の各ページは、一覧のレスポンスに `nextCursor` プロパティを返します。次のページを取得するには、それを `?cursor=` として渡します。`nextCursor` がなければ、一覧は完了しています。ページサイズは `count` で制御します (既定値 100、最大 200)。

クライアントスコープのトークンの場合、Users エンドポイントで 1 より大きい `startIndex` を要求すると、カーソルによるページングを使うよう促す `400` エラーが返されます。最初のページを越えるオフセットによるページングは提供されていません。`totalResults` は `nextCursor` が存在する間は**完全に省略され**、最後のページでのみ正確な合計を持ちます。返されたページのサイズを報告しないのは意図的です。かつて、同期するクライアントが `totalResults` を読み取り、それが直前に受け取ったリソースの数と等しいのを見て、ディレクトリ全体を保持したと判断した結果、テナントの読み取りが知らないうちに不足するということがありました。ループは `totalResults` ではなく必ず `nextCursor` に基づいて回し、`totalResults` がない場合はゼロではなく「まだ不明」として扱ってください。

**グループの一覧もカーソルでページングされます。** `GET /scim/v2/Groups` は、フィルターありとフィルターなしのどちらの形式でも `nextCursor` を返します。同じように従ってください。グループでは、既に `startIndex` を使っているクライアントのために引き続きこれを受け付けますが、`ServiceProviderConfig` では**公開されておらず**、これに頼るべきではありません。`pagination.index` は 1 つのコレクションではなくプロバイダーについての主張であり、`/Users` はそれをサポートしていないため、どこでも正しい値は `false` しかありません。どちらでも機能するカーソルを使ってください。

フィルターを指定したグループの一覧は、テナント全体を実体化するのではなく、範囲を限定したウィンドウ単位でスキャンします。そのため、先にまだ一致するものがあっても空のページを返すことがあります。その場合は `nextCursor` を返し、`totalResults` を**省略します**。カーソル付きの空のページは「続けて取得せよ」を意味し、カーソルのない空のページは、フィルターされた集合が本当に空であることを意味します。最初の空のページをコレクションの終わりとして扱わないでください。

`count=0` を指定すると、どちらのコレクションでもリソースを含まずに `totalResults` を返します (RFC 7644 §3.4.2.4)。負の `count` は、値を丸めずに `400` で拒否されます。

### PATCH によるグループのメンバーシップ {#group-membership-via-patch}
`PATCH /scim/v2/Groups/{id}` は、主要な ID プロバイダーが実際に送信するメンバーシップの形式を受け付けます。

- **メンバーの追加:** `path: "members"` と `{ "value": "user-id" }` オブジェクトの値配列を伴う `op: "add"`。重複は無視されます。
- **メンバーの置換:** `path: "members"` を伴う `op: "replace"` は、メンバーシップ全体を指定された配列で置き換えます。
- **特定のメンバーの削除 (値配列):** `path: "members"` と削除するメンバー ID の値配列を伴う `op: "remove"` (Entra ID が送信する形式)。
- **特定のメンバーの削除 (パスフィルター):** `path: 'members[value eq "user-id"]'` を伴う `op: "remove"`。ID はパスフィルターに含まれ、値はありません (Okta がプロビジョニング解除で送信する形式)。
- **全メンバーの削除:** `path: "members"` を伴い値のない `op: "remove"` は、グループを空にします。

配列でない `members` の値は `400 invalidValue` で拒否されます。

リクエストの適用中に削除されたグループへの `PUT` または `PATCH` は `404` を返し、グループは復活しません。

### グループからロールへのマッピング {#group-to-role-mapping}
SCIM グループのメンバーシップによって、アプリケーションのロールを付与できます。マッピングは (グループ, ロール) の組ごとに 1 行で、1 つのグループが複数のロールを付与することもできます。マッピングは**トークン発行時**に解決されます。ユーザーの実効ロールは、直接割り当てられたロールに、所属しているマッピング済みのすべてのグループのロールを加えたものです。そのため、グループのメンバーを追加または削除すると、ユーザーのレコードに触れることなく次のトークンから反映されます。マッピングのストアが空であれば何も起きません。

マッピングは `IScimGroupRoleMappingStore` (Azure と AWS のストレージプロバイダーが実装しています。それ以外の場合はインメモリの既定実装が登録されます) によって永続化され、SCIM API 自体ではなく、ホストするアプリケーションの管理画面で管理されます。

オプションで、`IncludeGroupsInTokens` を有効にしたクライアントは、発行されるトークンの `groups` クレームとして、ユーザーの SCIM グループの表示名も受け取ります。

## 組織スコープの SCIM {#organization-scoped-scim}

組織スコープの資格情報は、1 つの [組織](organizations) をプロビジョニングします。そのユーザーはその組織のメンバーであり、そのグループはその組織に属します。このページの他の箇所で 2 つの種類に違いがある場合、本文はクライアントスコープのトークンについて述べています。

### スコープ {#scope}

| 資格情報 | 作り方 | 限定される範囲 |
|---|---|---|
| `organizationScoped` であるライブラリのトークン | `POST /api/v1/scim/tokens` | その `organizationId` |
| [外部発行者](#external-issuers)のトークン | ID プロバイダーが署名します | そのテナントを保持する組織 |

```json
{ "clientId": "your-client-id", "organizationId": "org_acme", "organizationScoped": true }
```

- `organizationId` のない `organizationScoped` は `400 invalid_request` です。どの組織も指さない `organizationId` は `400 unknown_organization` です。
- `organizationId` だけを持つトークンは、スコープが限定され**ません**。作成するものに[タグを付け](#tagging-a-connectors-users-with-an-organization)、所有権は引き続きクライアントごとです。`organizationScoped` ができる前に作られたトークンは、スコープが限定されません。
- 一覧に表示される各トークンには `organizationScoped` が示されます。
- 組織にスコープが限定されたトークンの値は `authagonal_org_` で始まり、v0.32.0 以前のノードはこれに `401` を返します。

どちらの資格情報からも、その組織の同じメンバーと同じグループが見え、他の組織のものは何も見えません。クライアントスコープのトークンからは、組織スコープのトークンが作成したアカウントやグループは決して見えません。

スコープの限定されたライブラリのトークンにも `clientId` があるため、その `allowedEmailDomains` と `Scim:Clients:{clientId}:AllowedEmailDomains` は引き続き `userName` と `email` を制限します。それらの外にある値の `POST` は `400` になり、`PUT` や `PATCH` でアドレスをそれらの外に移すことはできません。外部発行者のトークンには、このような制限はありません。

| ステータス | 条件 |
|---|---|
| `401` | トークンが未知、失効済み、または期限切れ。そのクライアントが存在しないか無効化されている。その組織が存在しなくなった。外部トークンがいずれかのチェックに失敗した、またはそのテナントを保持する組織がない |
| `403` | 組織が無効化されている |
| `429` | 1 つの組織について、そのすべての資格情報を合わせて 1 分間に 200 リクエストを超えた |
| `503` | 発行者の鍵またはストアを読み取れない。`Retry-After: 30` |

### 外部発行者 {#external-issuers}

ID プロバイダーは、ライブラリのトークンの代わりに、自身のアクセストークンを送ることができます。受け付ける発行者を `Scim:ExternalIssuers` に列挙してください。次の例は Microsoft Entra の v1 トークンを受け付けます。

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

`Audiences` と `appid` の値は、お使いのディレクトリが送るトークンから取得してください。

| キー | 意味 |
|---|---|
| `Name` | 必須。大文字と小文字を区別せずに一意です。組織の設定はこの名前で発行者を指定します。 |
| `MetadataAddress` | 必須。署名鍵を示す OpenID メタデータドキュメントの `https` アドレスです。 |
| `Issuer` | 必須。想定する `iss` で、`{tenantid}` をちょうど 1 回含みます。 |
| `Audiences` | 少なくとも 1 つ。トークンはそのいずれかを持っている必要があります。 |
| `TenantClaim` | テナント ID を保持するクレーム。既定値は `tid` です。 |
| `RequiredClaims` | トークンが持っていなければならないクレームで、それぞれに許可される値は 1 つです。 |
| `AllowDelegatedTokens` | 既定値は `false` です。サインインした人のために発行されたトークンは、アクセストークンでも ID トークンでも拒否されます。 |

`Scim:ExternalIssuers` の下に、不完全なエントリや綴りを誤ったキーがあると、ホストは起動しません。

次のすべてが成り立つ場合に、トークンは受け付けられます。

- 発行者の鍵のいずれかで、`RS256`、`RS384`、`RS512`、`PS256`、`PS384`、`PS512`、`ES256`、`ES384`、`ES512` のいずれかを使って署名されている。
- `exp` を持ち、有効期間内であり、`Audiences` のいずれかを持っている。
- `iss` が、`{tenantid}` の位置にトークン自身のテナントクレームを入れた `Issuer` と一致する。
- `AllowDelegatedTokens` が有効でない限り、`scp` を持たず、アプリケーション自身のトークンであることを示している。つまり `nonce` を持たず、`idtyp: app` を示しているか、クライアント (`appid`、`azp`、または `client_id`) を示していて、`sub` がないか、`sub` がそのクライアントであるか、`scope` クレームがない状態で `sub` が `oid` と等しい。アプリケーショントークンがどちらにも当てはまらないプロバイダーでは、アプリケーションのトークンだけが持つ `RequiredClaims` と併せて `AllowDelegatedTokens` を有効にする。
- `RequiredClaims` のすべてのクレームが一致する。

`RequiredClaims` を設定してください。設定しないと、組織が保持するテナントについてそのようなトークンを取得できるアプリケーションは、どれでも受け付けられます。

署名鍵は `Cache:OidcDiscoveryCacheMinutes` の間キャッシュされます。未知のキー ID があると鍵を再取得しますが、多くても 30 秒に 1 回です。鍵を取得できない場合は、キャッシュされた鍵が最長 24 時間使われます。

### 組織の設定 {#organization-settings}

組織は、どのテナントが自分のものか、そして自分のディレクトリの名前がどのロールに対応するかを、`/api/v1/organizations/{id}/scim` で指定します (ルートとエラーコードは [管理 API](admin-api#scim-settings) にあります)。

```json
{
  "externalTenants": [{ "issuer": "entra-v1", "tenantId": "a-tenant-guid" }],
  "roleMap": { "OrgAdmin": ["Administrator"], "User": ["Member"] },
  "defaultRole": "Member",
  "groupRoles": { "Billing team": ["Auditor"] }
}
```

ある発行者の 1 つのテナントは、1 つの組織に属します。変更は、すべてのインスタンスで次の SCIM リクエストから適用されます。

### メンバー {#members}

- `GET /scim/v2/Users` は、参加の経路にかかわらず、組織のすべてのメンバーを一覧表示します。`active` は、メンバーシップが `active` で、アカウントが閉鎖されていない場合に `true` です。
- メンバーシップは、ディレクトリがその人をどう呼んでいるかを `scim` に保持します。`userName`、`externalId`、`createdAccount` (SCIM がアカウントを作成した) です。[メンバー API](admin-api#list-members) で確認できます。SCIM の `userName` はこの値で、ない場合はアカウントのメールアドレスです。リクエストがその人の `roles` を変更した後は、ディレクトリが割り当てた名前が `roleNames` に保持されます。名前を 1 つ削除すると、他の割り当て済みの名前が与えないロールだけが外れます。
- `userName eq` は、大文字と小文字を区別せずに、この値、次にメールアドレスの順で一致を調べます。`externalId eq` はこの値に完全一致します。
- `startIndex` と `count` が使え (既定値 100、最大 200。`count=0` は合計だけを返します)、`cursor` も使えます。`totalResults` は常に合計です。

### 人の追加 {#adding-people}

`POST /scim/v2/Users` は、アカウントを作成した場合、既存のアカウントを追加した場合、またはディレクトリがまだ名前を指定していなかったメンバーをリンクした場合に `201` を返します。

- `userName` は必須です。そのドメインは、この組織の[検証済みドメイン](organizations#verified-domains-and-automatic-membership)か、他の組織が検証していないサブドメインでなければなりません。そうでない場合は `400 invalidValue` です。申請が[失効](organizations#re-checking-a-verified-domain)したドメインは新しく誰も受け入れないため、まだ組織の有効または停止中のメンバーでないユーザーは、この場合も `400 invalidValue` です。ディレクトリがまだ指定していないメンバーは関連付けられます。そのドメインのアドレスは確認済みにならず、外部のアカウントを取り込む理由にもなりません。
- アカウントのメールアドレスは、プライマリのメール、なければ勤務先のメール、それもなければ `userName` です。
- そのメールアドレスを持つ既存のアカウントは参加します。そのアカウントがメンバーではなく、メールアドレスがこの組織のドメインになく、この組織のために作成されたものでもない場合は、`409 uniqueness` です。ディレクトリがリンクしていた状態で管理者が削除した人は、再び追加できます。
- メールアドレスが一度も確認されていない既存のアカウントは、この組織のディレクトリが初めてリンクする直前に、それまでそのアカウントへのサインインに使えたものをすべて失います。パスワード、第 2 要素、外部ログイン、セッション、グラントです。アカウントには[引き継いだ](self-service-sso#adopting-an-account-that-never-confirmed-its-email)ことが記録されるため、この方法で引き継がれた人を削除して再び作成しても何も削除されません。ディレクトリがリンクしていた間に管理者が削除した人を再び追加する場合も同様です。以前のリリースでリンクされたアカウントにはこの記録がありません。組織にも記録がない場合 (`DELETE` がメンバーシップを削除した場合や、このリリースより前に管理者がその人を削除または追加した場合) は、次の作成が初回として扱われます。アプリが拒否した作成は何も変更しません。この組織に招待されてまだ承諾していない人の招待リンクは引き続き使えます。ただし、サインインが発行した未使用のパスワード変更トークンもアカウントにある場合は、そのトークンとともにリンクも削除されるため、招待を送り直してください。
- すでにリンクされているメンバーは `409` です。この組織の別のメンバーが持つ `userName` や `externalId` も同様です。ただし、そのユーザーを無効にする `PUT` または `PATCH` は例外です(後述)。
- 新しいアカウントには、`organizationId` にその組織が設定されます。ただし、メールアドレスが別の組織の確認済みドメインにある場合は設定されません。メールアドレスは、組織のドメインにある場合か、プロビジョニングのアプリが `emailVerified` と応答した場合にのみ確認済みになります。
- 別の組織のドメインにあるアカウントの名前やメールアドレスを、このディレクトリが変更することはありません。また、アカウントをそのようなアドレスに移すこともできません。そのような人を削除した後に再び追加すると `409` になります。
- 追加される人について `active` を省略すると `true` を意味します。ブール値か、文字列 `"True"` と `"False"` を受け付けます。

### 人の変更 {#changing-people}

メンバーでない人に対する `PUT` と `PATCH` は `404` です。

- `active: false` はメンバーシップを停止し、`active: true` は `active` にします。
- `PUT` は、省略された氏名、言語、`externalId` を消去します。`PATCH` はそれらを保持します。どちらも `userName` は消去せず、ロールは `roles` が送られた場合にのみ変わります。
- `PATCH` は、`path` の有無にかかわらず `add` と `replace` を、`path` がある場合に限り `remove` を受け付け、`emails[type eq "work"].value` のようなフィルター付きパスも受け付けます。`userName` や `active` の削除、または `id`、`meta`、`groups` への書き込みは `400 mutability` です。
- メールアドレスが新しい `userName` に追従するのは、以前の `userName` がメールアドレスだった場合だけです。そのうえでアドレスが移されない場合 (本人が招待を承諾していない、ドメインの認定が失効している、下記の別のルールやトークン自身のドメインが拒否する)、その `userName` も保存されません。応答には以前の値が表示され、`userName eq` は以前の値に一致し続け、拒否の理由がなくなった後に同じリクエストを送るとアドレスが移されます。
- 他の誰かが持つ `userName`、`externalId`、メールアドレスは `409` です。例外は `active: false` を含む `PUT` または `PATCH` です。他のメンバーが持つ `userName` や `externalId` は変更されずに元のままとなり、他のアカウントが持つメールアドレスや無効なメールアドレスも同じく元のままで (`400 invalidValue` にはなりません)、リクエストの残りは適用され、応答には保存されている値が示されます。
- 作成が完了しなかった人への `active: true` は、そのドメインの申請が[失効](organizations#re-checking-a-verified-domain)している間、作成と同じく `400 invalidValue` で拒否されます。
- 招待されてまだ承諾していない人のアドレスは移されません。アドレスを移すことになるリクエストは、氏名、言語、メールアドレスのいずれも書き込まず、応答には保存されている値が示されます。そのような人を有効化または無効化しても、本人の承諾とはみなされません。削除して作成し直しても変わりません（[招待](organizations#invitations)）。

アカウントは複数の組織に所属できます。この組織が**氏名、言語、メールアドレス**を書き込めるのは、アカウントのメールアドレスと新しいメールアドレスがこの組織の検証済みドメインにある場合か、SCIM がこの組織のためにアカウントを作成し、どちらのメールアドレスも別の組織の検証済みドメインになく、他のどの組織にもその人がいない場合だけです。それ以外の場合、これらの変更は受け付けられますが適用されず、応答にはアカウントが保持している内容が示されます。`active`、`roles`、`userName`、`externalId` は引き続き適用されます。アカウントの現在のメールアドレスのドメインの登録が[失効](organizations#re-checking-a-verified-domain)している間は、ドメインだけを根拠にメールアドレスを変更することはありません。新しいメールアドレスが書き込まれるのは、SCIM がこの組織のためにアカウントを作成した場合だけです。

ライブラリは、SCIM からのエンタープライズ属性、住所、電話番号、写真を保持しません。これらや、保持しないその他の属性は、受け付けたうえで無視されます。

### アカウントと `active` {#accounts-and-active}

`Scim:DeactivateAccounts` (既定値 `false`) は、ディレクトリがアカウントの閉鎖も行うかどうかを指定します。

| リクエスト | 無効 | 有効 (組織が管理するアカウントの場合) |
|---|---|---|
| `active: false` | メンバーシップを停止 | アカウントの閉鎖も行う |
| `DELETE` | メンバーシップを削除 | アカウントの閉鎖も行う |
| `active: true`、または人を追加する `POST` | メンバーシップを `active` にする | 閉鎖されたアカウントの再開も行う |

閉鎖されたアカウントはサインインできず、そのセッションとグラントは失効します。**アカウントが閉鎖されると、その人はすべての組織で利用できなくなります。** アカウントが削除されることはありません。

組織がアカウントを管理するかどうかは、`userName` ではなくアカウントの**メールアドレス**で決まります。

- この組織の検証済みドメインにある場合: 管理します。
- 別の組織の検証済みドメインにある場合: `userName` が何であっても、管理しません。
- どの検証済みドメインにもない場合: アカウントがこの組織のために作成されたものである場合 (`createdAccount`、またはアカウントの `organizationId`) に限り、管理します。人をインポートするホストは、この 2 つのいずれかを設定する必要があります。

組織が管理しないアカウントについては、`active` と `DELETE` はメンバーシップだけを変更し、どちらも閉鎖されたアカウントを再開しません。組織が管理するアカウントが閉鎖されている場合は、誰が閉鎖したかにかかわらず再開します。この設定を再び無効にしても、何も再開されません。クライアントスコープのトークンは、この設定の影響を受けません。

`DELETE` は、その人を組織のグループからも削除し、`204` を返します。繰り返した場合は `404` です。API 経由の削除と同じく、アカウントの `organizationId` がこの組織を指していて、アカウントのメールアドレスが組織の検証済みドメインにある場合は、それも消去します。それ以外の場合は、ディレクトリが同じ人をもう一度追加できるように値が残ります。その値、またはドメイン内のメールアドレスに対する `AllowAutoMembership` によって、それでもその人が参加できてしまう場合は、メンバーシップを削除せず [`removed`](organizations#granting-membership) として残します。その人のトークンがこの組織を示すことはなく、SCIM とメンバー API には表示されず、サインインで再び追加されることもありません。(`RequireMembershipForTokens` が無効な組織は、それを要求するリクエストには引き続き示されます。)それ以外の場合はメンバーシップが削除され、後で `AllowAutoMembership` を有効にするか、その人が組織自身の SSO 接続でサインインすると、再びメンバーになります。`DELETE` はプロビジョニングのアプリを呼び出しません。アプリは `organization.member.removed` [イベント](organizations#organization-events)でそれを知ります。

### 席の確認 {#seat-check}

`active` が誰かを有効にする場合 (新しいメンバー、招待中または停止中のメンバー、あるいは閉鎖されたアカウントの再開)、最初にすべてのプロビジョニングのアプリに確認します。[組織への受け入れ](provisioning#organization-admission)を参照してください。拒否は、アプリの理由を含む `400 invalidValue` です。それ以外の失敗は `503` で、リクエストは再送できます。

### ロール {#roles}

組織スコープのユーザーには `roles` があります。ロールマップは、ディレクトリの名前を[組織ロール](organizations#organization-scoped-roles)に変換します。ホストは、すべての組織に対する既定値を設定します。

```json
{ "Scim": { "RoleMap": { "OrgAdmin": ["Administrator"], "User": ["Member"] }, "DefaultRole": "Member" } }
```

- 組織独自の `roleMap` は、`Scim:RoleMap` 全体を置き換えます。組織の `defaultRole` は `Scim:DefaultRole` より優先され、どちらも設定されていない場合は `Member` が使われます。名前の照合は大文字と小文字を区別しません。ライブラリはマップを同梱していません。
- ディレクトリが管理するのは、マップに挙げられたロールと既定のロールだけです。`AccountOwner` のようなその他のロールは、追加も削除もされません。
- マップに挙げられていない値は無視され、ログに記録されます。管理されるロールが 1 つもないメンバーには、既定のロールが与えられます。
- 応答の `roles` には、その人が持つロールに対応するマップの名前が列挙されます。先頭のものには `primary` が付きます。
- フィルターによる `remove` は `roles[value eq "…"]` または `roles[primary eq "…"]` を受け付けます。それ以外のフィルターは `400 invalidFilter` になります。

### グループ {#groups}

- グループは組織に属します。その組織のすべての組織スコープの資格情報から同じグループが見え、他のグループは `404` です。
- グループのすべてのメンバーは、組織のメンバーでなければなりません。`POST` と `PUT` は、拒否した各メンバーを示したうえで、`400 invalidValue` で丸ごと拒否されます。`PATCH` は残りを適用してから `400` を返します。
- `externalId` は組織内で一意です。`Auth:MaxScimGroupsPerClient` は 1 つの組織が持てるグループの最大数で (`403`)、`Auth:MaxScimGroupMembers` も適用されます。
- 組織の設定の `groupRoles` は、グループの `displayName` (大文字と小文字を区別しません) をロールに対応付けます。これらはメンバーの他のロールと同じように扱われますが、別に保持されます。[組織スコープのロール](organizations#organization-scoped-roles)を参照してください。SCIM の `roles` には表示されません。
- テナント全体の[グループからロールへのマッピング](#group-to-role-mapping)は、組織のグループを読み取ることはありません。
- `groups` クレームに組織のグループが載るのは、その組織の `active` なメンバーに対してその組織向けに発行されたトークンだけです。
- `ReceiveGroups` を持つアプリは、変更のたびに確認を受けます。[グループコールバック](provisioning#group-callbacks)を参照してください。
- `503` は、アプリまたはストアが失敗したことを意味します。リクエストを再送してください。

### 監査とイベント {#audit-and-events}

監査の操作者は、ライブラリのトークンでは `scim:{clientId}/token/{tokenId}`、外部トークンでは `scim:organization:{orgId}` です。アクションは `scim.organization_member_added`、`scim.organization_member_linked`、`scim.user_created`、`scim.user_replaced`、`scim.user_patched`、`scim.user_deleted`、`scim.group_created`、`scim.group_replaced`、`scim.group_patched`、`scim.group_deleted` で、それぞれに組織の ID が付きます。

`IAuthHook` は新しいアカウントと変更されたアカウントについて通知を受けますが、削除については受けません。メンバーシップの変更は[組織イベント](organizations#organization-events)を発生させます。`userName` や `externalId` だけの変更では何も発生せず、拒否されたリクエストでも同様です。

## 既知の制限事項 {#known-limitations}

- **グループのサイズ:** グループは `Auth:MaxScimGroupMembers` (既定 10,000) が上限です。また、グループは 1 つの項目として保存されるため、ストレージプロバイダーにも固有の上限があります。Azure Table Storage では 1 MiB (既定の 10,000 が収まります)、DynamoDB では 400 KB (36 文字の ID で約 10,500 メンバー) です。プロバイダーが保持できないグループは `400` `invalidValue` で拒否され、元のまま残ります。
- **一括操作なし:** ユーザーとグループは個別にプロビジョニングする必要があります。
- **ソートなし:** ユーザーの一覧は、カーソルによるページングではストレージの順序で返されます。グループの一覧は作成日順です。
- **パスワード管理なし:** SCIM でプロビジョニングされたユーザーは SSO でのみ認証します。
- **消去ではなくトゥームストーン:** `DELETE` は、ローカルのユーザーレコードを完全に削除するのではなく、リソースを無効化してトゥームストーン化します (RFC 7644 §3.6 に従い、以降の `GET` は 404)。消去には管理 API を使ってください。
- **クライアント ID:** クライアント ID を `organization:` で始めないでください。組織のグループはそのプレフィックスの下に保存されます。
- **同時作成:** 同じ瞬間に 2 つの `POST` が行われると、1 つの組織の 2 人のメンバーに同じ `externalId` が付くことがあります。
- **管理者による削除中のディレクトリの削除:** 組織のディレクトリの `DELETE` が、同じ人を管理者が削除するのと同時に実行されると、その後に `removed` のメンバーシップ行が書き戻されることがあります。管理者がそのメンバーを `DELETE` すると消えます。
- **組織の削除中の追加:** 組織が削除されるのと同時に追加された人には、存在しなくなった組織の `active` なメンバーシップが残ることがあります。
- **グループへの同時追加:** 同じグループに同時にメンバーを追加する 2 つの `PATCH` リクエストは、エラーなしで片方の追加しか残らないことがあります。欠けた方を送り直せば追加されます。
- **作成中に取られた `externalId`:** `/scim/v2/Users` への `POST` で、書き込み中にその `externalId` が別のアカウントに取られると `500` が返り、作成されたアカウントは `externalId` の索引がなく、アプリにもプロビジョニングされないまま残ります。
- **二重に拒否された変更:** `externalId` を別のアカウントに取られた `PUT` または `PATCH` が、元に戻す前に自分のアカウントが再び書き換えられていた場合は `500` を返し、変更の残りは適用されたままになります。
