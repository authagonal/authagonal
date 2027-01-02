---
layout: default
title: 組織
nav_order: 14
locale: ja
---

# 組織

組織とは、テナントの中にいる 1 つの顧客のことです。1 つのデプロイメントで多数の顧客にサービスを提供できます。各組織は独自の ID と独自のメンバーを持ち、アプリケーションが受け取るトークンには組織ごとの `org_id` が載ります。

## 概要 {#overview}

組織の機能ができる前は、ユーザーのレコードが `OrganizationId` という文字列 (TCC プロビジョニングまたは SCIM トークンへの結び付けによって書き込まれる) を持っており、その文字列が `org_id` クレームとして出力されていました。その組織が*何であるか*、誰が所属しているか、そもそもその組織として認証できるのかどうかを表す場所はどこにもありませんでした。

`Organization` は組織にレコードを与えます。変更不可の不透明な ID、変更不可でテナント内で一意のスラッグ、表示名、有効フラグ、メタデータの入れ物、そしてブランディングの上書きです。`OrganizationMembership` は誰が所属しているかを記録するもので、その組織のトークンの発行を実際に認可するのはこれです。

**何のためのものか。** 製品を顧客ごとにデプロイしている (アプリのインスタンスが 1 つ、データベースが 1 つで、ホスト名で解決する) ISV は、1 つのテナントと、顧客ごとに 1 つの組織を登録します。そのアプリケーションはアクセストークンから `org_id` を読み取り、自分がサービスを提供しているインスタンスでないものはすべて拒否します。以前はアプリケーションが自分で行っていたルーティングの判断を、今では認可サーバーが行い、署名されたクレームによって証明します。

**分離の境界は引き続きテナントです。** 署名鍵、発行者、ユーザーストアはそれぞれ 1 つです。組織はその境界の*内側で* ID を区分するものであり、2 つ目の境界を作るものではありません。1 つのテナント内の 2 つの組織はユーザーディレクトリを共有し、1 人のユーザーが複数の組織に所属することもできます。

**まだサポートされていないもの:**

- **組織選択画面はありません。** 複数の組織に所属するユーザーが、どの組織も指定していないリクエストを送ると、`account_selection_required` を受け取ります。これはリライングパーティーがパラメーターを付けて再試行することで対処できるエラーです。ユーザーに選択を求めるホスト型の画面はありません。
- **組織の管理の委任はありません。** 顧客自身の管理者が自分たちのメンバーを管理できるようにする権限はありません。

## 組織の作成 {#creating-an-organization}

組織は `IOrganizationStore` を通じて保存されます。組織を作成するには、その前に永続的な実装が必要です。組み込みの既定実装は空で読み取り専用であり、書き込みは、欠けている登録を示すメッセージとともに拒否されます。これは意図的なものです。組織のレコードはトークンの発行を左右するものであり、プロセスローカルのディクショナリでは、失効を把握していないすべてのノードがトークンを発行し続けてしまうからです。

独自の組織ストアは `Organization.SignInRules`、`Organization.Scim`、`Organization.DomainsCheckedAt` と、各ドメインの `LastConfirmedAt`, `FirstMissedAt`, `LastMissedAt`, `MissedChecks`, `LapsedAt` を永続化する必要があります。独自のメンバーシップストアは、メンバーシップの `GroupRoles`、`NeverAdmitted` と、`TurnedOff` と `RefusedUserName` を含む `Scim` リンク全体を永続化する必要があります。独自の SCIM トークンストアは `ScimToken.OrganizationScoped` を永続化する必要があります。これを持たずに読み戻された組織スコープのトークンは `401` で拒否されます。独自の SCIM グループストアは、書き込みのたびに新しい `ScimGroup.WriteId` を設定し、それと `ScimGroup.Unconfirmed` を永続化する必要があります。

```csharp
await organizationStore.UpsertAsync(new Organization
{
    Id = "org_7f3a",              // opaque, immutable, emitted as org_id
    Slug = "international-sos",   // tenant-unique, immutable, emitted as org_slug
    DisplayName = "International SOS",
    CreatedAt = DateTimeOffset.UtcNow,
});
```

`Slug` は `^[a-z0-9](?:[a-z0-9-]{0,62}[a-z0-9])?$` に一致しなければなりません。小文字の英字、数字、および途中のハイフンからなる 1～64 文字で、先頭と末尾にはハイフンを置けません。小文字なのは、`organization` パラメーターがスラッグの検索の前に小文字化されるためです。大文字を含むスラッグは、どのリクエストからも決して解決できない値になってしまいます。

`Slug` はテナント内で一意でなければならず、**ID とスラッグは 1 つの名前空間を共有します**。ストアは、スラッグが既に別の組織に使われているアップサートを拒否し、同様に、スラッグが別の組織の ID と等しいもの、ID が別の組織のスラッグと等しいものも拒否します。1 つの値に 2 つのレコードが該当すると、`organization` パラメーターはある組織を意味するのに、保存されているすべての ID は別の組織を意味する、ということになってしまいます。

`Id` は `^[A-Za-z0-9._~-]{1,200}$` に一致しなければなりません。これは `organization` パラメーターと同じ形式なので、どの ID も必ずパラメーターとして送信できます。この形式から外れる ID はどのリクエストからも選択できず、そのような ID に制限されたクライアントはすべてのリクエストを拒否することになります。

`Id` には、スラッグに使えない文字 (大文字、`.`、`_`、`~`) を少なくとも 1 つ含める**ことを推奨します**。ID とスラッグは 1 つの検索用の名前空間を共有しており、すべて小文字の値はスラッグとして先に解決されます。そのため、それ自体がスラッグの形をした ID は、後で誰かがそのスラッグを取ったせいで作成時に拒否される可能性がありますが、スラッグに使えない文字を含む ID ではそれは決して起きません。新しい ID に推奨する形式は、`org_` プレフィックス付きの不透明な値 (`org_7f3a9c`) です。`_` はスラッグに使えないので、プレフィックスだけでこれが保証されます。規約は強制されておらず、このフィールドに既に入っている値は任意です。それらは下流アプリの TCC `/try` レスポンス (`TccProvisioningOrchestrator`) や、オペレーターによる SCIM トークンへの結び付け (`ScimToken.OrganizationId`。`ScimUserEndpoints` が新しいユーザーに記録します) から来たものです。

`Id` と `Slug` はどちらも事実上変更できません。リライングパーティーはこれらを自分がサービスを提供しているインスタンスと比較し、ハードコードするので、どちらかを変更すると、エラーメッセージのない障害になります。`DisplayName` は自由に変更でき、画面に表示されるのはこちらです。

## メンバーシップの付与 {#granting-membership}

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

`Status` は `invited`、`active`、`suspended` のいずれかです。**トークンの発行を認可するのは `active` だけです。** アカウント自身の `OrganizationId` はメンバーシップに由来するものではなく、`invited` のメンバーシップがそれを取り消すことはありません。招待されていて、アカウントがすでにその組織を指している人は、引き続き `org_id` を受け取ります (下のルール 5)。 削除ではなく停止にすれば、誰が誰を招待したかの記録が残ります。4 つ目の値 `removed` は、組織のディレクトリからの [SCIM `DELETE`](scim#accounts-and-active) だけが書き込みます。行を削除してもその人を締め出せない場合に使われます。これはメンバーシップではありません。メンバー API と SCIM には表示されず、どちらかを通じてその人を追加すると、新しい行で置き換えられます。`IOrganizationMembershipStore` を直接読み取るホストにはこれらの行が見えるため、読み飛ばす必要があります。管理者がメンバー API で `removed` の行を `DELETE` すると `204` が返り、ディレクトリによる締め出しが解除されます。自動メンバーシップが有効な場合、条件を満たす人は次のトークンで再びメンバーになります。これらの行を一覧するルートはありません。

### 招待 {#invitations}

`invited` 行には `InvitedByUserId`、`InvitedAt`、被招待者に提示されたロールが入ります。管理 API は組織に誰かを招待するときにこの行を書き込みます([ユーザーを招待する](#inviting-people))。ホストが自前で書き込むこともできます。ライブラリは次の 3 つの場合に、この行を `active` に昇格させます(ロール、招待者、招待日時は保持し、`JoinedAt` を設定します)。

- **招待を受け入れたとき。** 招待リンクからパスワードを設定するとメールアドレスが確認され、ライブラリのアクティベーションフックがそのユーザーの `invited` メンバーシップをすべて `active` に変更し、`organization.member.joined` を書き込みます。
- **組織スコープの SAML または OIDC 接続によるサインイン。** 組織自身の IdP がその人を保証することで、招待が受諾されます (`FederatedOrganizationBinding`、0.30.2)。これがなければ、SSO でしかサインインしない招待者は、メンバーシップによる制限でトークンを拒否されてしまいます。
- **自動メンバーシップ** (後述)。ユーザーが条件を満たす場合です。`JoinedAt` を記録するのは、本人自身のサインイン時だけです。

[ディレクトリ](scim#changing-people)が人のアドレスを移すのは、その人にどの組織の**未承諾の招待**もない場合だけです。招待は、招待した時点から本人が承諾するまで未承諾で、次のいずれかで終わります。

- 本人がメールで送られたリンク (メール確認、パスワードの再設定、招待) を開く: アカウントのすべての未承諾の招待。
- 組織自身の SAML または OIDC 接続でのサインイン: その組織の招待。
- 本人自身のサインインで[自動メンバーシップ](#verified-domains-and-automatic-membership)がその人を加える、またはすでに有効なメンバーであると確認する: その組織の招待。
- 管理者がメンバーを `active` として追加する、または `active` にする: その組織の招待。

ディレクトリの操作 (作成、`active: true`、`PUT`、`PATCH`) は招待を終わらせません。メンバーの削除 (ディレクトリまたは管理者による) や再追加でも終わりません。未承諾の間、メンバーシップは `invited` であるか、`InvitedAt` があり `JoinedAt` がありません。承諾済みのメンバーを管理者が `invited` に戻すと、新しい未承諾の招待になります。このとき `JoinedAt` は空になります。メンバーシップの変更はアドレスについて何も記録しないため、招待の再送でパスワード、認証要素、外部サインインが残るかどうかは、そのアドレスに対する受諾の記録で決まります (後述)。未承諾の招待があるメンバーシップがなくなると、アカウントの属性 `authagonal:server_record_no_registration_can_write:never_accepted:{organizationId}` に記録されます。組織の削除では記録が常に書かれるわけではありません。組織を削除しても、その招待は同じように未承諾のままですが、組織の削除時にまだ残っているメンバーシップ行については例外が 1 つあります: アカウントに現在のアドレスに対する受諾の記録がある場合、またはいずれかの組織のディレクトリがそのアカウントを作成し、まだ紐付いている場合は、記録を書かず、その組織の以前の記録も削除し、その招待は未承諾ではなくなります。行がすでにない場合は、以前の削除で残った記録はそのまま残ります。すでに使われているアカウントがあります。現在のアドレスに対する受諾の記録があるアカウント、サインインしたことがあるアカウント (記録されたサインインまたはリンクされた外部ログイン)、組織のディレクトリが作成し、まだ紐付いているアカウントです。そのようなアカウントでは、その後削除された組織についての記録は未承諾の招待として数えられなくなるため、ディレクトリがアドレスを移すことを妨げません。それ以外のアカウントでは、引き続き数えられます。その記録を書く余地がアカウントになく、削除済みのメンバーシップも残らない場合、記録はメンバーシップとともに失われます。アカウントに記録できる組織は 20 までです。他の 20 の組織の未承諾の招待がすでに記録されている場合は、記録されてから最も長いものが削除され、新しい記録が入ります。

`suspended` と `removed` の行は、これらのどの場合も状態が変わりません。承諾すると `JoinedAt` が記録されるだけです。

### 検証済みドメインと自動メンバーシップ {#verified-domains-and-automatic-membership}

`Organization.Domains` は組織が申請したメールドメインを保持します。各要素は `OrganizationDomain { Domain, VerificationToken, CreatedAt, VerifiedAt }` と、[再確認](#re-checking-a-verified-domain)が保持する値(`LastConfirmedAt`, `FirstMissedAt`, `LastMissedAt`, `MissedChecks`, `LapsedAt`) です。再確認が正常な申請を最後に照会した日時は、組織全体で 1 つの `Organization.DomainsCheckedAt` に記録されます。`Domain` は小文字で、空白と末尾のドットなしで保存されます。管理 API は申請されたドメインを保存し、`VerificationToken` を含む DNS TXT レコードで管理権限を証明し、`VerifiedAt` を設定します([ドメインの検証](#domain-verification))。レコードは[再確認](#re-checking-a-verified-domain)されるため、公開したままにする必要があります。独自の検証を持つホストは、`"verified": true` でドメインを検証済みとして登録できます。この場合は DNS の確認なしに `VerifiedAt` が設定され、`VerificationToken` は保持されないため、レコードは照会されません。自分で `VerifiedAt` を設定するホストは、同じ理由で `VerificationToken` を空にしておきます。

`Organization.AllowAutoMembership` (既定では無効) を使うと、ユーザーは招待なしで参加できます。組織が**明示的に**選択され (引き継がれたリフレッシュグラント、`organization` パラメーター、組織スコープの接続、またはまさにその組織だけに制限されたクライアント)、ユーザーが有効なメンバーシップを持っていない場合、次の条件が**すべて**満たされればユーザーはメンバーになります。

- 組織が有効で、`AllowAutoMembership` がオンになっている
- `AuthUser.EmailConfirmed` が true である
- メールアドレスの最後の `@` より後の部分を小文字にしたものが、`VerifiedAt` が設定され、`LapsedAt` が設定されていないドメインと**完全に**一致する。検証済みの `acme.com` は `user@eu.acme.com` を受け入れません。

`EmailConfirmed` は、アドレスがいつ、どのように確認されたかを問いません。以前に確認されたアカウントは、組織がドメインを検証する前に別の接続経由のサインインで確認されたものを含め、条件を満たします。

行が存在しなければロールなしの `active` として作成され、`invited` の行は昇格され、`suspended` と `removed` の行には決して手を触れません。これは認可時とすべてのリフレッシュ時に適用されます。そのため、フラグがオンの間は、条件を満たすメンバーの行を削除しても締め出すことはできません (次のトークンで再び参加します)。代わりに停止してください。`AuthUser.OrganizationId` から引き継いだだけの組織に自動参加することはありません。自動参加はそれぞれ Information レベルでログに記録されます。

本人自身のサインイン (認可、または本人が承認するデバイス) では、行がすでに `active` であっても、組織への[招待](#invitations)を承諾したことになります。リフレッシュと、管理者が要求するトークンは、誰もサインインさせません。`invited` の行は昇格されますが `JoinedAt` は記録されず、本人がサインインするまで招待は未承諾のままです。

### SCIM トークンによるメンバーシップ {#membership-from-a-scim-token}

`organizationId` 付きで発行された SCIM トークンは、その値を作成する各ユーザーの `org_id` として刻印します。`POST /api/v1/scim/tokens` は、SSO 接続と同様に、どの組織も指さない `organizationId` を `400 unknown_organization` で拒否し(形式が不正なものは `400 invalid_request`)、管理 API で発行したトークンが、どの組織にも載っていないタグを持つことはありません。ID が組織を指す場合、作成時にロールなしの `active` メンバーシップも書き込まれ、`scim.organization_member_added` が監査に記録されます。すでに何も指さない ID を持つトークンは、単なるタグのままです。作成時のみで、その後の同期でタグの付け直しやメンバーの追加は行われません。[SCIM](scim#tagging-a-connectors-users-with-an-organization) を参照してください。

このようなトークンは組織に限定されません。[組織スコープ](scim#organization-scoped-scim)の資格情報は限定され、その組織のメンバーとグループをプロビジョニングします。

### 一覧表示と削除 {#listing-and-deleting}

`IOrganizationStore.ListPageAsync(cursor, limit)` と `IOrganizationMembershipStore.ListByOrganizationPageAsync(organizationId, cursor, limit)` は 1 ページ分 (`Items` と不透明な `NextCursor`。最後のページでは null) を返します。`limit` は 1..200 の範囲に収められ、不正な形式のカーソルは `ArgumentException` をスローします。カーソルはキーセットに基づくため、読み取りの合間に行が追加・削除されても、ページがずれたり重複したりすることはありません。どちらにもページングなしの一覧に基づく既定の実装があるため、独自のストアもそのままコンパイルできます。Azure Table のストアは、サーバー側の範囲クエリでこれらをオーバーライドしています。

管理用の `DELETE /api/v1/profile/{userId}`、クライアントスコープのトークンの SCIM の `DELETE /scim/v2/Users/{id}`、または SCIM の再利用の経路でユーザーを削除すると、そのユーザーが持つすべてのメンバーシップも削除されます (`IOrganizationMembershipStore` を伴う `AccountArtefactPurge.PurgeAsync`。ストアを 3 つ取るオーバーロードはメンバーシップを何も消去しません)。独自の削除経路を持つホストもメンバーシップのストアを渡さなければなりません。そうしないと、組織は削除されたメンバーを一覧に表示し続けます。

## HTTP で組織を管理する {#administering-over-http}

管理 API(`AdminApi:Enabled`、管理スコープ)は、組織、メンバーシップ、ドメイン、招待を管理します。[管理 API](admin-api#organizations) のページに、すべてのリクエスト、成功ステータス、エラーコードがあります。概要は次のとおりです。

| ルート | 目的 |
|---|---|
| `GET /api/v1/organizations`、`POST /api/v1/organizations` | 一覧(ページ分割)と作成 |
| `GET /api/v1/organizations/{idOrSlug}`、`PUT /api/v1/organizations/{id}`、`DELETE /api/v1/organizations/{id}` | 取得、更新、削除(メンバー、組織の SCIM グループ、組織スコープの SCIM トークンも一緒に削除) |
| `GET /api/v1/organizations/{id}/members`、`POST /api/v1/organizations/{id}/members`、`PUT /api/v1/organizations/{id}/members/{userId}`、`DELETE /api/v1/organizations/{id}/members/{userId}` | 一覧、追加、ステータスとロールの変更、削除 |
| `POST /api/v1/organizations/{id}/domains`、`POST /api/v1/organizations/{id}/domains/{domain}/verify`、`DELETE /api/v1/organizations/{id}/domains/{domain}` | メールドメインの申請、証明、解放 |
| `GET /api/v1/organizations/{id}/events` | 組織の記録済み[イベント](#organization-events)を新しい順に返す(イベントが有効でない場合は 404) |
| `GET /api/v1/organizations/{id}/scim`、`PUT /api/v1/organizations/{id}/scim`、`DELETE /api/v1/organizations/{id}/scim` | 組織の [SCIM 設定](admin-api#scim-settings)の取得、設定、削除 |
| `GET /api/v1/organizations/{id}/sign-in-rules`, `PUT /api/v1/organizations/{id}/sign-in-rules`, `DELETE /api/v1/organizations/{id}/sign-in-rules` | 組織のサインインルールの取得、設定、削除 |
| `POST /api/v1/organizations/backfill` | 従来の `OrganizationId` の値を組織に変換 |
| `GET /api/v1/profile/{userId}/organizations` | ユーザーが所属する組織 |
| `POST /api/v1/profile/invite`、`POST /api/v1/profile/{userId}/resend-invite` | メールで招待、招待の再送 |

ライブラリの SQL、DynamoDB、Azure Table ストアでは、組織の削除と重なった更新は `404 organization_not_found` を返し、組織を書き戻しません。

誰かの追加中に削除された組織には、誰も残りません。メンバー API、招待、SCIM の作成、自動参加、組織自身の SSO 接続、バックフィルは、いずれも行を書き込んだ後で組織を読み直し、組織がなくなっていれば行を取り戻します。その場合、メンバー API と招待は `404 organization_not_found` を返し、招待は自分が作成したアカウントを削除します。組織のディレクトリには `404` を返します。自動参加で誰かを参加させていた場合、そのリクエストには、存在しない組織の場合と同じように応答します。クライアント単位のトークンによる SCIM の作成は、組織なしでアカウントを作成します。バックフィルはそのメンバーシップを数えません。組織自身の接続を通じたサインインは完了しますが、セッションはその組織に結び付いたままになります。認可は、接続の組織がなくなったセッションすべてと同じく、`access_denied` で拒否します。以前に削除された組織をまだ指定している接続も同じで、こちらもメンバーシップは残りません。

失敗時は `{ "error": "<code>", "error_description": "..." }` を、`400`(入力が不正)、`404`(見つからない)、`409`(競合)、または `502`(`invite_email_failed`)で返します。組織は、ドメイン、メタデータ、ブランディングを含めて 1 つの保存項目であるため、ストレージプロバイダーが保持できる大きさ (Azure Tables では 1 つのプロパティで 64 KiB、全体で 1 MiB、DynamoDB では 400 KB) を超える組織は `400 organization_too_large` になります。

## ドメインの検証 {#domain-verification}

`POST /api/v1/organizations/{id}/domains` に `{ "domain": "acme.com" }` を送ると、未検証のままドメインを申請し、公開すべきレコードを添えて `201` を返します。`recordName`(`_authagonal-org.acme.com`)と `recordValue`(`authagonal-org-verify=<token>`)です。トークンは 256 ビットの乱数で、申請ごとに 1 つです。その名前に、その値とまったく同じ内容の TXT レコードを公開してから、`POST /api/v1/organizations/{id}/domains/acme.com/verify` を呼び出します。

一致すると `VerifiedAt` が設定され、`organization.domain_verified` が書き込まれます。失敗は `409 verification_failed` で、`verified: false` を伴う `200` になることはなく、その説明には公開すべきレコードの名前と値、および見つかったものが記されます。検証済みのドメインを検証すると、変更なしで返されます。ただし失効している場合はレコードを改めて照会し、一致すれば失効を解除して `organization.domain_recovered` を書き込みます。ドメインは、検証済みかどうかにかかわらず、最大で 1 つの組織にしか属せません(`domain_taken`)。ドメインを削除すると、今後の自動参加は止まりますが、誰も除外されません。

DNS の読み取りは `ITxtResolver`(`Authagonal.Core.Services`)を経由します。`ResolveTxtAsync(name, ct)` は、ある名前に公開された TXT の値を返し、その名前のサーバーが何もないと答えた場合は空のリストを返し、クエリが失敗したときは例外を投げます(`verification_failed` として報告され、例外のテキストは返されません)。既定は DnsClient で実際の DNS を読み取り、1 つのレコードの文字列を 1 つの値に連結します。`TryAdd` で登録されるため、`AddAuthagonal()` より前に登録したリゾルバー(社内のもの、DNS over HTTPS など)が優先されます。独自のリゾルバーはキャッシュを持ってはいけません。呼び出しのたびに DNS に問い合わせないと、削除されたレコードが見つかり続けます。

### 検証済みドメインの再確認 {#re-checking-a-verified-domain}

ドメインは持ち主が変わることがあるため、一度の証明は永久には有効ではありません。サーバーはおよそ 1 日に 1 回、すべての検証済みドメインのレコードを改めて照会します。不検出でも失効でもないドメインを正常なドメインと呼びます。組織の正常なドメインのうち、独自の `lastConfirmedAt`(後述)を持たないものはまとめて照会されます。そのうち 1 つが照会の時期になると、同じ実行ですべてが照会されます。独自の日時を持つ正常なドメインはその日時を基準に照会され、ほかのドメインを照会の時期にすることはありません。レコードが欠けているドメインや失効したドメインは、それぞれ自身の最後の不検出を基準に照会されます。照会の結果は次の 3 つのいずれかです。

- **見つかった**: 申請のトークンを持つレコードがあります。独自の日時を持たない正常なドメインには何も書き込まれません。組織の照会がすべて終わると、1 回の書き込みでその組織の `DomainsCheckedAt` が照会の開始日時に設定されます。そのため、正常な確認だけの 1 日は、ドメインがいくつあっても組織への 1 回の書き込みです。確認が完了しなかった正常なドメイン(数えられなかった照会の失敗や、ストアの失敗)があっても、この書き込みは保留されません。この書き込みでそのドメインに独自の `LastConfirmedAt`(それまで示していた日時)が与えられ、その日時を基準に照会の時期になると単独で改めて照会されます。組織の行にその日時を書く空きがない場合、`DomainsCheckedAt` はそれらを付けずに書き込まれ、該当するドメインは実行の日時に確認されたものとして示されます。通常は次の実行です。1 つの組織で 10 件を超える確認が完了しなかった場合は、リゾルバーかストアに障害があるため、何も書き込まれず、次の実行ですべてが改めて照会されます。レコードが 1 件も見つからなかった場合も、何も書き込まれません。ただし例外が 1 つあります。すべての確認が完了し、組織の行に空きがなくて記録できなかった不検出がある場合は、それらのうち独自の `lastConfirmedAt` を持たないドメインがスイープのたびに改めて照会されないように、`DomainsCheckedAt` は書き込まれます。正常なドメインがすべて独自の日時を持つ場合、この書き込みは行われません。不検出や失効の状態だったドメインは、不検出の記録が消去されて `LastConfirmedAt` が付き、その後そのレコードを見つけた実行が `DomainsCheckedAt` を書き込むときに取り除かれます。独自の日時を持つドメインだけを照会した実行は、その組織に独自の日時を持たない正常なドメインもある場合、`DomainsCheckedAt` を変えず、見つかったドメインに日時を記録します。
- **見つからない**: DNS が、その名前は存在しない、TXT レコードがない、またはどのレコードにもトークンがない、と答えました。失敗した照会が不検出として数えられる場合もあります(後述)。最初の不検出で `FirstMissedAt` が設定され、レコードが最後に見つかった日時が申請の `LastConfirmedAt` に残されます(組織の行にその余地がある場合)。`MissedChecks` は回数を数えます。レコードが猶予期間(既定は 7 日)を通してずっと欠けていて、かつ 3 回以上の確認で見つからなかった時点で、ドメインは**失効**します(`LapsedAt`)。 猶予期間は `FirstMissedAt` から、その後の同じくレコードが見つからない確認までを測ります。対象となるのは、間隔が猶予期間、または `IntervalHours` の 2 倍がそれより長い場合はその長さを超えない確認の連続だけです。直近の未検出がそれより前の場合、`FirstMissedAt` と `MissedChecks` は最初からやり直しになります。そのため、ドメイン数に対して 1 回の実行で扱う件数が少なすぎて、あるドメインの確認の間隔がその両方を超えると、何も失効しません。`Organizations:DomainRecheck:MaxLookupsPerRun` か猶予期間を大きくしてください。スイープが既定のままで 1 回の実行の問い合わせ件数が足りていれば、レコードが欠けたままのドメインは、最初の不検出から、猶予期間と約 2 回分の間隔に確認 1 回ごとのスイープ 1 回分を加えた時間以内に失効します。猶予期間がどれだけ短くても、3 回の確認で見つからない必要があります。`GraceDays` が `0` の場合は、間隔にかかわらず 3 回の未検出でドメインが失効します。
- **失敗**: タイムアウト、`SERVFAIL`、`REFUSED`、リゾルバーがない、リファラル、その他その名前について何も示さない応答です。この場合、サーバーは申請者の誰も管理していない対照名 `Organizations:DomainRecheck:ControlName` (既定は `example.com`) を照会します。対照名に応答があれば、サーバーの DNS は動作していて、このドメインの名前だけが失敗しています。この確認は不検出として数えられ、猶予期間と監査の行は同じです。対照の照会も失敗した場合は何も変わらず、そのドメインは期限が来たままになるため、後の実行で改めて確認されます。これに期限はありません。対照名に応答が得られない間は、失敗した照会が数えられることはなく、どれだけ長く続いてもそれによってドメインが失効することはありません。実行のたびに、該当するドメインごとに警告がログに記録されます。したがって、DNS クエリを送れないサーバーがドメインを失効させることはなく、ドメインの持ち主が照会を失敗させて古い証明を生かし続けることもできません。最後の点が成り立つのは、リゾルバーが期限切れのレコードをいつかは返さなくなる場合に限られます。期限切れのレコードを無制限に返すように設定されたリゾルバーは、照会が失敗するようになっても古いレコードで応答し続けるため、そのレコードは見つかったものと扱われます。

失効したドメインでは、アドレスを理由に自動で参加する人はいなくなり、組織のディレクトリも、`userName` がそのドメインまたはそのサブドメインにある人を新たに追加しません (それ自体で検証されたサブドメインは、そのサブドメインの申請で判断されます)。`POST` はこの規則を `emails` のアドレスには適用しません。失効したドメインや組織の検証済みドメイン外のアドレスでアカウントを作成した場合、プロビジョニングのアプリが `emailVerified` と応答しない限り、そのアドレスは未確認のままです。ただし、まだ有効または停止中のメンバーでない人に対する `active: true` の `PUT` や `PATCH` は、アカウントの現在のアドレスにもこの規則を適用します ([SCIM](scim#organization-scoped-scim) を参照)。組織自身の OIDC 接続と SAML 接続は、サインインルールでテナントやホステッドドメインに固定されているかどうかにかかわらず、これまでどおりメンバーを追加し続けます。組織が持っているものは変わりません。引き続きドメインを保持するので他の組織は申請できず、`VerifiedAt` は残り、失効そのものが既存のメンバーから何かを取り除くことはなく、セッションとメンバーシップはそのまま残ります (その後のアドレス変更やサインインで起こりうることは、次の 2 つの段落のとおりです)。レコードを再び公開すると次の確認で失効が解除されます。`POST /api/v1/organizations/{id}/domains/{domain}/verify` を呼べばすぐに解除されます。組織の SCIM トークンは、`userName` がそのドメインにあり、まだ有効または停止中のメンバーでないユーザーを `POST` でも `active: true` でも追加せず、そのドメインのアドレスを理由に外部のアカウントを取り込むことも、そのアドレスを確認済みにすることもありません。ディレクトリがまだ指定していないメンバーは、ディレクトリに関連付けられます。そのドメインの[サインインルール](#sign-in-rules)は引き続き適用されます。

ディレクトリがメンバーを失効したドメイン内の別のアドレスに移すと (新しいメールアドレス、または以前の `userName` がメールアドレスだった場合の新しい `userName`)、そのアドレスは、裏付けるものがないため未確認になります。以前のアドレスが確認済みであっても同じです。ディレクトリによる[アドレスの変更](scim#a-change-of-address)の後はいつもそうであるように、新しいアドレスが証明されるまで、アカウントがそれまで持っていたものではアカウントを開けません。パスワードによるサインインは `403 address_changed` を返します。アカウントがすでに持っている会社のサインインはアドレスを証明でき、アドレスは未確認のままです。サーバーがサインインに確認済みのアドレスを要求する場合 (既定ではそうです)、パスワードによるサインインはその後、アドレスが確認されるまで `403 email_not_confirmed` を返します。そのアドレスに送られたパスワードリセットのリンクを使えば確認できます。アカウントが持っていなかったログインで初めてサインインすると、アカウントはメールアドレスを一度も確認していないものとして扱われ、サインイン手段は[最初からやり直し](self-service-sso#adopting-an-account-that-never-confirmed-its-email)になります。

組織自身の SSO 接続は、失効したドメインを根拠に[別の組織に属するアカウント](self-service-sso#an-account-that-belongs-to-another-organization)を引き継ぐことはなくなります。そのため、2 つの組織のメンバーで OIDC の subject や SAML の NameID が変わった人は、ドメインが失効している間はこの組織の接続で拒否され、検証済みの間は受け入れられます。これは組織自身のメンバーにも及びます。別の組織にも属していて、その接続でまだサインインしたことのない有効なメンバーは、`access_denied` で拒否されます。そのドメインの[サインインルール](#sign-in-rules)がその接続だけを許可している場合は、パスワードによるサインインとパスワードのリセットも拒否されるため、レコードが再び見つかるか、管理者がアカウントをリンクする ([`POST /api/v1/profile/{userId}/identities`](admin-api)) まで、そのメンバーはサインインできません。ディレクトリがアドレスを変更したこのようなメンバーは、アドレスが別の方法で[証明](scim#a-change-of-address)されるまで、アカウントがすでに持っているログインでも拒否されます。作成が完了しなかった人を有効化するディレクトリからの `PUT` または `PATCH` は、作成と同じく `400 invalidValue` で拒否されます。

**既知の制限。** DynamoDB と Azure Table ストアでは、組織はサイズに上限のある 1 つの項目です。不検出の最小の形(後述)さえ収まらないほど上限に近い状態で保存された組織は、不検出を記録できず、失効しません。そのドメインを照会する実行のたびに、容量がないという警告がログに出ます。組織を小さくすると、以降の実行で記録されます。

レコードが公開されている間、トークンは誰でも見られます。これはどの DNS 証明にもある限界です。後からドメインを持った人がトークンを控えていれば、再び公開できます。するとレコードは見つかったものと扱われ、失効も解除されます。ドメインを組織から削除すると、その申請は完全に終わります。改めて申請すると新しいトークンが作られるためです。また、再帰リゾルバーはレコードの TTL が切れるまでキャッシュから応答し続けることがあるため、削除したレコードがその間は見つかる場合があります。期限切れのレコードを返すように設定されたリゾルバーも、TTL を過ぎて応答し続けます。その期間に上限がなければ、古いレコードがいつまでも見つかることがあります。サーバーが使うリゾルバーには上限が必要です。

最初の不検出と失効は、それぞれ警告としてログに記録され、監査されます(`organization.domain_missed`、`organization.domain_lapsed`)。レコードが再び見つかると `organization.domain_recovered` が書き込まれます。管理 API はドメインの `lastConfirmedAt`, `firstMissedAt`, `lastMissedAt`, `missedChecks`, `lapsedAt` と、組織の `domainsCheckedAt` を返します。`lastConfirmedAt` はレコードが最後に見つかった日時です。申請自体が日時を持つ場合は、`domainsCheckedAt` にかかわらずその日時です。日時を持たない正常なドメインは組織の `domainsCheckedAt` を示し、`verifiedAt` のほうが後であればそちらを示します。管理者が `"verified": true` で作成した申請は検証トークンを持たず、照会されることはなく、`null` を示します。失効したドメインでも `verified` は `true` のままです。完了できなかった確認はそれぞれ、ドメインの組織と最後に確認された日時とともに警告としてログに記録されます。レコードが見つかった場合は組織の行の容量を使いませんが、不検出の記録には容量が必要です。収まらない不検出や失効は、最小の形でもう一度書き込みます。不検出は `lastConfirmedAt` なしで、失効は `lapsedAt` と `lastMissedAt` だけ(`firstMissedAt`、`missedChecks`、`lastConfirmedAt` なし)です。この形の失効は、その前に記録した不検出より容量が小さいため、不検出が記録されたドメインには失効する余地があります。不検出の最小の形さえ収まらない場合は記録されず、余地ができるまでドメインは失効しません。その `lastConfirmedAt` は、申請が独自の日時を持つ場合はその日時のままです。持たない場合は、レコードが見つからなかったにもかかわらず、組織の `domainsCheckedAt` の時点で確認されたものとして表示され続けます。実行のたびに、不検出を記録できなかったドメインを組織ごとに最大 10 件まで名前を挙げて警告し、残りは件数を示します。`DomainsCheckedAt` の余地さえない場合は警告でそのことが示され、ドメインは実行のたびに改めて照会されます。不要になったドメインを削除してください。管理者による編集は、読み取った時点の組織を保存します。そのため、確認や `verify` の記録中に行われた編集は、記録されたばかりの内容を取り消すことがあります。確認の結果は次の確認で改めて記録されます。最初の `verify` が編集によって取り消された場合、申請は未検証のままになり、未検証の申請はどの確認の対象にもなりません。`verify` をもう一度呼び出してください。

再確認の対象は、`VerifiedAt` と `VerificationToken` の両方を持つ申請だけです。トークンのある申請にホストが自分で `VerifiedAt` を設定した場合も、他と同じように再確認されます。トークンを空にするか、再確認を無効にしてください。SQL、DynamoDB、Azure Table の各ストアでは、読み取れない組織の行はスキップされてログに記録され、修復されるまでそのドメインは再確認されません。

**アップグレード後。** 再確認は既定で有効です。以前のバージョンで検証された申請は `VerifiedAt` の時点で最後に確認されたものとみなされるため、最初の起動後まもなく照会されます。その TXT レコードがすでに削除されていると、約 1 週間後にそのドメインは新しいメンバーを自動で受け入れなくなります。元に戻すにはレコードを再び公開してください(ドメインの `recordName` と `recordValue` は管理 API で確認できます)。再確認を無効にするには `Organizations:DomainRecheck:Enabled` を `false` にします。すでに失効したドメインは、改めて検証するまで失効したままです。その他の設定は[構成](configuration#verified-domain-re-check)を参照してください。

**実行する主体。** `AddAuthagonal` は、再確認をホステッドサービスとしてクラスターのリーダーで実行します。マルチテナントのホストのように `AddAuthagonalCore` で構築したホストにはこのサービスがありません。1 つのノードで、各テナントのスコープ内で `OrganizationOperations.RevalidateDomainsAsync(options, cursor, ct)` を呼び出し、そのテナントの `NextCursor` を次の呼び出しに渡してください。

サーバーのリゾルバーが、単に扱っていないだけの名前を存在しないと答える場合(スプリットホライズン DNS やフィルタリング DNS)は、不検出として数えられます。独自の `ITxtResolver` を登録するか、再確認を無効にしてください。対照名は、申請されたドメインがある DNS にサーバーが到達できないときには、必ず照会が失敗するものでなければなりません。`Organizations:DomainRecheck:ControlName` を変更するのは、サーバーのリゾルバーが申請されたドメインには応答し、`example.com` には応答しない場合だけにしてください。内部のリゾルバーだけが扱う名前は、すべての公開ドメインの照会が失敗していても応答があるため、それらのドメインが失効してしまいます。

ローリングアップグレード中に古いノードが組織を保存すると、新しいフィールドは失われます。その場合、猶予期間は最初からになり、失効していたドメインは再び失効するまでメンバーを受け入れます。古いノードは失効を考慮しません。

**DNS の証明なしで検証済みにする。** ドメインについて自前の証明を持つホストや、別のシステムから検証済みドメインを取り込むホストは、TXT レコードを省略できます。`{ "domain": "acme.com", "verified": true }` を付けた `POST /api/v1/organizations/{id}/domains` は、新しい申請でも既存の未検証の申請でも、ただちに検証済みとして登録し、`VerifiedAt` を設定します。他の組織のドメインは引き続き `409 domain_taken` で、フラグがなければ申請は未検証のままです。監査行は `organization.domain_added`(新しい申請)または `organization.domain_verified`(既存の申請)で、詳細は `proof=none` で終わります。この申請は検証トークンを保持しないため、公開するレコードはなく、再確認の対象にもなりません。すでに検証済みの申請はトークンを保持したまま引き続き再確認され、`"verified": true` では失効は解除されません。トークンのない申請では `recordValue` は空文字列です。そのような申請が未検証または失効している場合、`verify` はまずトークンを割り当て、公開すべきレコードを示して `409 verification_failed` を返します。

### 検証済みドメインがシングルサインオンで意味すること {#what-a-verified-domain-means-for-single-sign-on}

検証済みのドメインは、その組織が保持します。**別の**組織に属する SSO 接続は、そのドメインのアカウントを引き継ぐことも作成することもできません。`AllowedDomains` にそのドメインを列挙しているテナントレベルの接続は、既存のアカウントを引き継ぎ、確認済みのアカウントを作成します。`AllowedDomains` のないテナントレベルの接続は、そのドメインのアカウントを引き継がず、未知のユーザーをメールアドレス未確認として作成します。すでに上流のサブジェクトにリンクされたアカウントは、ディレクトリによる[アドレスの変更](scim#a-change-of-address)が未証明の場合を除き、改めて判定されません。完全な規則は[組織が検証したドメイン](self-service-sso#domains-an-organization-has-verified)にあります。

どの組織も検証していないドメインは保護されません。検証せずに申請するだけでは、どの接続がそのドメインを代弁できるかは何も変わりません。それでも、組織自身の接続はそこで[別の組織に属するアカウント](self-service-sso#an-account-that-belongs-to-another-organization)を引き継ぎません。

## バックフィル {#backfill}

組織が導入される前、`AuthUser.OrganizationId` は自由テキストでした。`POST /api/v1/organizations/backfill` は、その文字列が完全に一致するユーザーをまとめ、異なる値ごとに組織を 1 つ作成し、各ユーザーに `active`(ロールなし)のメンバーシップを作ります。スラッグは値を小文字にし、それ以外の文字の連続をハイフン 1 つにまとめたものです(衝突した場合は `-2`、`-3` と続きます)。表示名は値そのもので、組織にはメタデータキー `legacyOrganizationId` の印が付きます。本文は `{ "dryRun": true }` です。**ドライランが既定**で、本文がない場合も同様であり、何も書き込みません。

再実行しても冪等です。ある値ですでに印が付いた組織は、名前が変更されていても再利用され、すでにメンバーシップを持つユーザーは `usersSkipped` に数えられます。応答には `dryRun`、`organizationsCreated`、`membershipsCreated`、`usersSkipped`、`organizations`(最初の 50 件。それぞれ `legacyValue`、`slug`、`users` を持つ)、`truncated` が含まれます。1 回の実行で走査するのは最大 50,000 ユーザーで、`truncated: true` は再実行が必要という意味です。実際の実行では `organization.backfill` が書き込まれます。

## ユーザーを招待する {#inviting-people}

`POST /api/v1/profile/invite` は `email`(必須)、`firstName`、`lastName`、`locale`、`organizationId`、`organizationRoles` を受け付けます。アカウントを即座に作成し(未確認で、使えるパスワードはありません)、リンクをメールで送ります。応答は `200` で `{ "userId", "email" }` です。`organizationId` を指定すると、ロール、`InvitedByUserId`(呼び出した管理者)、`InvitedAt` を持つ `invited` メンバーシップも書き込み、メールには組織名とそのブランディングが使われます([ブランディング](branding#organisation-branding-in-invitation-emails))。組織に関するすべての確認はアカウントが作られる前に行われるため、拒否された招待が孤立したユーザーを残すことはありません。招待できるのは新しいアカウントだけです。既存のアドレスは `409 user_already_exists` となり、既存のユーザーは `POST /api/v1/organizations/{id}/members` で追加します。

リンクには、有効期間 7 日の 1 回限りの `password_reset` グラントが含まれ、既存の `POST /api/auth/reset-password` が引き換えます。引き換え用の別のエンドポイントはありません。パスワードを設定するとアドレスが確認され、`IAuthHook.OnEmailConfirmedAsync` が発火し、ライブラリ自身のアクティベーションフックがそのユーザーの `invited` メンバーシップをすべて `active` に変更し(ロール、招待者、招待日時は保持し、`JoinedAt` を設定)、新しいメンバーを操作者として `organization.member.joined` を書き込みます。`suspended` または `active` の行には触れず、ストアの障害はログに記録されるだけで確認を失敗させることはなく、フックは冪等です。ホストがどのようなフックを登録していても、ライブラリが `OnEmailConfirmedAsync` を発火する場所ならどこでも実行されます。

`POST /api/v1/profile/{userId}/resend-invite` は新しいリンクを生成して送信します。`404 user_not_found`、アドレスが確認済みの場合は `400 already_accepted`(代わりにパスワードリセットを使用。そのメールはパスワードを持つアカウントにのみ送られます)、送信が例外を投げた場合は `502 invite_email_failed` です。[ディレクトリがアドレスを変更した](scim#a-change-of-address)アカウントは、新しいアドレスが証明されるまで、確認済みとも受諾済みとも数えられません。リンクは送られ、アカウントが持っていたものは先に削除されます。ドメインが接続にルーティングされているために新しいアドレスではパスワードでサインインできない場合は、代わりに `409 address_confirmation_required` が返り、何も削除されません。[アドレスを確認済みにしてください](scim#what-an-administrator-can-do)。まだ確認されていないアカウントは、アドレスのドメインの[サインインルール](#sign-in-rules)がパスワードを認めていない場合も、すべて同じ応答になります。リンクはパスワードを設定するもので、そこではそれが拒否されるためです。何も削除されず、メールも送られません。最初の招待はより寛容で、送信に失敗してもログに記録されるだけで、ユーザーとリンクは存在します(招待は再送できるため)。再送された招待は、ユーザーの `invited` メンバーシップがちょうど 1 つのときに組織名を含みます。**一度も確認されていないアドレスに再送する前に確認してください。** アカウントに現在のアドレスに対する受諾の記録がない限り、再送はまずパスワード、外部サインイン、第二要素、セッション、グラント (送信済みのパスワードリンクと招待リンクを除く) を削除し、本人は新しいリンクから設定し直すことになります。受諾は 1 つのアドレスに対して、そのダイジェストとして記録され、アカウントがそのアドレスを持つ間だけ有効です。別のアドレスに移されたアカウントは改めて受諾する必要があります。元に戻して再び認識されるのは、その間に別のアドレスに対する記録が作られていない場合だけです。アカウントが持てるこの記録は 1 つです。記録されるのは、メールで送られた確認リンクまたはパスワードリンクをたどったとき (招待の受諾はこのリンクをたどります)、管理者がアドレスを確認したとき (`POST /api/v1/profile/confirm-email`、または `PUT /api/v1/profile` への `emailConfirmed: true`)、アカウントが持つアドレスに対して信頼された接続からサインインしたとき (そのサインインがそのアドレスを示し、プロバイダーが `email_verified: false` を返さず、ドメインが別の接続にルーティングされていない場合)、そして確認済みアドレスがその状態を失うときです: `emailConfirmed: false`、ディレクトリによる名前の変更、インポートや移行。組織への追加やメンバーシップの有効化はアドレスについて何も示さないため、何も記録しません。再送の実行中にそのような記録が作られたかアドレスが確認されたことが分かると、再送は `already_accepted` を返し、何も送りません。再送がアカウントに最後に書き込んだ後で受諾した人は、受諾に使ったものを保持し、メールはそのまま送られます。すでに始まった削除は最後まで行われます: メールで送られたリンクをたどって設定したパスワードは残りますが、パスワードが消去された後、外部サインインが削除される前に受諾が記録されたサインインには、どちらも残りません。その場合は招待をもう一度送ると、リンクが送られ、何も削除されません。以前のリリースはこの記録を書いていないので、以前のリリースからの未確認のアカウントには記録がありません。再送するとアカウントは最初からやり直しになり、本人はメールから改めて受諾します。これには次が含まれます: v0.32.0 で招待され、送られたリンクを一度もたどらず、組織の OIDC または SAML 接続でのサインインだけで受諾した人 (アップグレード後のサインインで上記のとおりアドレスが記録されていない場合。接続がそのアドレスに対して信頼されていないとき、またはプロバイダーが別のアドレスを示すときは、サインインしても何も記録されません)、リンクで受諾した後に管理者がアドレスを未確認にしたアカウント、インポートされた、または管理者が作成して一度も確認されていないアカウント (毎日使われていても同じです)。そのようなアカウントの内容を保つには先に再送せず、管理者が `PUT /api/v1/profile` の `emailConfirmed: true` でアドレスを確認済みにしてください。ディレクトリがアドレスを変更した場合は、同じリクエストで新しいアドレスを `email` として送る必要もあります。その後、再送は `already_accepted` を返し、何も削除しません。アカウントにパスワードがあり、アドレスのドメインにパスワードを禁じる[サインインルール](#sign-in-rules)がない場合は、代わりに本人がパスワードリセットを使うこともでき、そのリンクは受諾を記録します (変更されたアドレスが未証明のアカウントでは、リセットするとアカウントにあるものが削除されます)。それ以外の場合は何も送られません。すでに送信済みの招待リンクは、アカウントのアドレスが送信先のままである間は引き続き使えます。

メールは `IEmailService.SendUserInviteEmailAsync(toEmail, tenantName, acceptUrl, locale, ct, organization)` を経由します。これは既定の実装を持つインターフェースメンバーで、その本体は承認リンク付きのパスワードリセットメールを送信するため、独自の `IEmailService` を持つホストでも機能するリンクが届きます。独自の招待を送るにはオーバーライドしてください。組み込みの送信者は、ライブラリが対応している場合は招待する管理者の言語(認識できる最初の `Accept-Language`、なければリクエストの `locale`)で、なければ被招待者の言語で、それもなければ英語で招待を作成します。

`IInviteLinkBuilder`(`Authagonal.Core.Services`)は、リンクの宛先を決めます。`Task<string> BuildAcceptUrlAsync(string token, Organization? organization, CancellationToken ct = default)` です。既定は `{issuer}/accept-invite?p=<token>` を返し、組織への招待では `&organization=<slug>` が付き、どちらもエスケープされます。ページを別の場所(組織独自のドメインなど)で提供するには、`AddAuthagonal()` より前に独自の実装を登録してください(`TryAdd` で追加されます)。招待と再送は、すべてのリンクをこれを通じて生成します。

## 招待の承認ページ {#the-accept-invite-page}

ログインアプリは `/accept-invite` を、`/login` のベースパスの外側、ホストのルートで提供し、スタンドアロンサーバーの SPA フォールバックがそれを配信します。トークンを `p` から読み取り、新しいパスワードを 2 回入力させ、パスワードポリシーで検証して `/api/auth/reset-password` に送信します。リンクに `organization` が含まれていると、ページはその組織の名前を表示します。ホストのブートデータ(`getOrganization()`)が同じ組織を保持していれば表示名で、そうでなければリンクのスラッグで表示され、スタンドアロンサーバーが表示するのはこのスラッグです。トークンがないリンクでは、「無効または期限切れ」というメッセージが表示され、フォームは表示されません。不明または期限切れのトークンでは、パスワードの送信時に同じメッセージが表示されます。サーバーが拒否したパスワード(`weak_password`)では、サーバーのメッセージが表示されます。文言は 11 言語すべてに用意されています。npm パッケージをベースにしたホストは、`@authagonal/login` から `AcceptInvite` をインポートして `/accept-invite` にマウントします。

## コードからサービスを呼び出す {#calling-the-services-from-code}

エンドポイントは薄く作られています。`OrganizationOperations` と `UserInviteOperations`(`Authagonal.Server.Services`、スコープ付きで `TryAdd` により登録)がすべてのルール、エラーコード、監査行を担うため、ホスト独自の画面(ポータルのルートやツール)からこれらを呼び出して、同じ行を書き込めます。`OrganizationOperations` には `ListPageAsync`、`GetAsync`、`CreateAsync`、`UpdateAsync`、`DeleteAsync`、`ListMembersPageAsync`、`AddMemberAsync`、`UpdateMemberAsync`、`RemoveMemberAsync`、`AddDomainAsync`、`VerifyDomainAsync`、`RemoveDomainAsync`、`ListUserOrganizationsAsync`、`BackfillAsync` があり、`UserInviteOperations` には `InviteAsync` と `ResendInviteAsync` があります。`OrganizationScimOperations` には `GetSettingsAsync`、`SetSettingsAsync`、`ClearSettingsAsync` があります。監査の操作者は文字列として受け取り、HTTP の型は一切使いません。誰がこれらを呼び出せるか(誰が組織に招待できるか、招待をどのくらいの頻度で再送できるか)は、ホストのポリシーです。

それぞれ `OperationResult<T>` を返します。`Outcome`(`Ok`、`Invalid`、`NotFound`、`Conflict`、`Failed` のいずれか)、`Value`、`Error`(コード)、`Message`、`Fields`、`Succeeded` です。管理 API は結果を `400`、`404`、`409`、`502` に対応付けます。一覧は `ResultPage<T>`(`Items` と `NextCursor`)を返します。`ListUserOrganizationsAsync` と `BackfillAsync` は値をそのまま返します。

## サインインルール {#sign-in-rules}

組織は、メンバーがどのサインイン方法で入れるかを定められます。ルールは `Organization.SignInRules` で、HTTP で設定し([管理 API](admin-api#sign-in-rules))、組織とともに各ストアに保存されます。null はルールなしを意味し、ホストが提供するすべての方法が許可されます。これはプロパティができる前と同じで、それ以前に書かれた行は null として読まれます。ルールを設定せず `registrationDomains` も指定しないホストでは、どの応答も変わりません。

```json
{
  "methods": ["password", "entra"],
  "tenantPins": { "entra": ["a-tenant-guid"] },
  "hostedDomainPins": ["google"]
}
```

- `methods` は許可するものを列挙します。`password`、`passkey`、またはテナントレベルか組織専用の OIDC または SAML 接続の ID です。ホストの Microsoft、Google、Apple のサインインは OIDC 接続なので、ホストが付けた ID で指定します(上の `entra` と `google` は例にすぎません)。少なくとも 1 つ必要です。
- `tenantPins` は、`methods` にある OIDC 接続に、その接続が受け入れる Entra のテナント ID を対応付けます。その接続でのサインインは、id_token の `tid` がそのいずれかである場合にのみ成功します(大文字小文字は区別しません)。テナントはルールで指定するもので、検索はされません。
- `hostedDomainPins` は、`methods` にある OIDC 接続のうち、`hd` が組織の検証済みドメインのいずれかである id_token だけを受け入れるものを列挙します。個人の Google アカウントには `hd` がないため拒否されます。

ピンは id_token のクレームを読むので、ピンを持てるのは OIDC 接続だけです。SAML 接続にピンを付けると `400 invalid_pin` になります。接続を別の組織に移すと、実質的に元の組織のルールから外れ、元の組織のアドレスはその接続でサインインできなくなります。そのため、先に新しいルールを設定してください。

### どのルールがアドレスに適用されるか {#which-rule-holds-an-address}

アドレスには、**検証済み**ドメインがそのアドレスのドメインと最も長く一致する組織のルールが適用されます。ラベルは右から順にたどり、`p@eng.acme.com` には、検証済みの `acme.com` より先に検証済みの `eng.acme.com` が適用されます。参加するのはルールを持つ組織だけで、未検証のドメインは誰にも適用されず、組織が有効かどうかにかかわらずルールは適用されます。ルールのないアドレスは制限されません。

各プロセスは組織のルールと検証済みドメインのスナップショットを保持し、`Cache:SignInRulesCacheSeconds`(既定は `30`、[構成](configuration)を参照)より古くなると作り直します。作り直しの合間のサインインは組織ストアを読みません。このプロセスによる組織への書き込みはスナップショットをただちに破棄し、別のインスタンスでの変更はこの時間内に反映されます。作り直しに失敗した場合は、ルールなしとして判定せず、その作り直しを必要としたサインインを失敗させます。

### 拒否が伝える内容 {#what-a-refusal-says}

ルールが許可しない方法は、コード `sign_in_method_not_allowed` と、許可された方法を表示名で示す `error_description` で拒否されます。"Your organization requires you to sign in with Acme Entra, a passkey or your email and password."(API の応答は英語です)。接続が先、次にパスキー、最後にパスワードの順です。ルールが許可している接続でも、そのトークンがピン留めされたテナントやホスト型ドメインのものでない場合(あるいは `tid` も `hd` もない場合)は、`sign_in_account_not_managed` と "Your organization requires you to sign in with your organization's Acme Entra account." で拒否されます。応答には `allowedMethods` が含まれ、サインインアプリはコードに対する独自の翻訳を表示します。[認証 API](auth-api#sign-in-rule-refusals) を参照してください。

### ルールが適用される場所 {#where-a-rule-is-enforced}

| 入口 | 扱い | 拒否の形 |
|---|---|---|
| `POST /api/auth/login` | `password` | `403`。`sso_required` の確認の後、パスワードの確認の前なので、誤ったパスワードにも正しいパスワードと同じ応答を返します |
| `POST /api/auth/mfa/passwordless/complete` | `passkey` | `403`。`sso_required` の確認の後 |
| OIDC コールバック | 接続。`tid` と `hd` のピン付き | エラーを付けたリダイレクト。サインインアプリには `?error=<code>` として届き(`idp_hint` の場合、またはサインインが組織の接続へルーティングされた場合はアプリケーション自身に届く)、ジャストインタイムのユーザー作成の前 |
| SAML ACS | 接続 | 同じリダイレクト。ユーザー作成の前 |
| `POST /api/auth/register` | `password` | 外部の方法がちょうど 1 つ許可されている場合はその接続へ向けた `409 sso_required`、それ以外は `403` |
| `POST /api/auth/forgot-password`、`POST /api/auth/reset-password` | `password` | `403`。メールは送信されません |

ルールは、保存されたユーザーがいればそのアドレスで、いなければサインインが持ってくるアドレスで見つけます。拒否では何も残りません。ユーザーもセッションも作られません。パスワードリセットはトークンの使用時に確認されます。ルールより前に送られたリセットリンクや招待はルールの後では拒否され、パスワードは変わらず、トークンは消費されません。招待の受諾はパスワードリセットを経由するので、ルールは招待された人にも及びます。

ルールは、[変更されたアドレス](scim#a-change-of-address)が未証明のアカウントにも適用されます。ルールがパスワードを認めていない場合、リセットのリンクは送られず、会社のサインインやパスキーの拒否には `address_changed_contact_admin` が返ります。会社のサインインがアドレスを証明するか、管理者がアドレスを確認済みにします。

### セッションの再確認 {#a-session-is-checked-again}

セッションは自分がどうサインインしたかを覚えています。そのクッキーには `sign_in_method` クレーム(`password`、`passkey`、接続 ID、または管理者が発行したトークンでは `urn:authagonal:admin-token`。ID が `password` または `passkey` の接続は、代わりに `urn:authagonal:connection:password` または `...:passkey` を持ちます。どのルールの一覧にもこの値は含まれないため、ルールはそれを拒否し、組み込みの方法として数えられることはありません)があり、これがトークンに入ることはありません。サインインを完了させる MFA の手順は、完了させる方法をそのまま保ちます。TOTP で完了したパスワードのサインインは `password` のままです。クレームより前のクッキーは、`upstream_connection_id` があればその接続として、なければ `password` として扱われます。

- **`/connect/authorize` では**、クッキーのセッションの方法がルールで許可されなくなった場合、あるいはフェデレーションされた `tid` や `hd` がピンを通らなくなった場合、セッションはサインアウトされ、サインインしていないものとして扱われます。`prompt=none` なら `login_required`、そうでなければサインインアプリで、リクエストに指定がなければユーザーのアドレスを `login_hint` にします。方法が今も通るセッションには触れません。`Authagonal.Protocol` から authorize を提供するホストは、`UserStoreOidcSubjectResolver.ResolveAsync` から同じ応答を得ます。これは `OidcRejection.LoginRequired` で拒否します。
- **リフレッシュでは**、`ResolveRefreshAsync` が `OidcRejection.AccessDenied` で拒否します。これはそのリフレッシュを拒否し(`400 invalid_grant`)、グラントは取り消さないので、ルールがそのセッションの方法を再び許可すれば、セッションは戻ります。方法は `OidcSubject.SignInMethod` としてグラントに載り、ピンが読むフェデレーションされた `tid` と `hd` も、`OidcSubject.SignInTenantId` と `OidcSubject.SignInHostedDomain` としてそのそばに載ります。いずれもトークンに入ることはありません。デバイスグラントは承認したセッションのものを引き継ぎます。
- **デバイスの承認では**(`POST /api/auth/device/approve`)、承認するクッキーのセッションが `/connect/authorize` と同じように確認されます。方法またはピンが通らなくなったセッションはサインアウトされ、セッションのない呼び出し元と同じく `401 not_authenticated` で応答され、デバイスコードは未承認のままです。
- **管理者が発行したトークン**(`POST /api/v1/token`)は `urn:authagonal:admin-token` と記され、対象外です。サインインした人がいないので、確認するものがありません。

コード交換は再確認されません。コードは、直前に確認した authorize が発行するからです。

### 登録ドメイン {#registration-domains}

テナントレベルの OIDC または SAML 接続は `registrationDomains` を指定できます。これは、登録時にその所有者をこの接続へ誘導するメールドメインです。これにより、「この会社の全従業員は Microsoft 接続で登録する」というポリシーが構成になります(`["acme.com", "acme.co.uk"]`)。適用されるのは登録時だけで、組織のルールの後です。まず組織のルールが決め、パスワードを許可するルールがあれば、接続が何を述べていてもそのアドレスは登録できます。列挙されたドメインはそのサブドメインにも及び、最も長い一致が優先されます。`allowedDomains` と違い、パスワードによるサインインを拒否することはありません。応答はサインイン自身の `409 sso_required` で、`redirectUrl` はアドレスを `loginHint` として運びます。組織専用の接続は持てません(`400 invalid_request`)。

### sign-in-methods の照会 {#the-sign-in-methods-lookup}

`GET /api/auth/sign-in-methods?email=` は匿名で、アドレスが使える方法を答えます。これによりサインインアプリは該当する方法だけを表示でき、組織がメンバーのサインイン方法を制限していることを知らせる通知も出せます。読むのはアドレスのドメインだけで、アカウントが存在するかどうかは決して答えません。[認証 API](auth-api#sign-in-methods) を参照してください。

ここでもエンドポイントは薄く作られています。`OrganizationSignInRulesOperations` には `GetSignInRulesAsync`、`SetSignInRulesAsync`、`ClearSignInRulesAsync` があり、`AddDomainAsync` は任意の `verified` を受け取ります。`SignInRuleService` は、すべての入口が問い合わせる唯一の場所です。`FindAsync`、`EvaluateAsync`、`EvaluateRegistrationAsync` が判定し、`GetSignInMethodsAsync` が照会に答えます。別の経路で組織を書き込むホストは、`Invalidate()` を呼ぶか、スナップショットが古くなるのを待ちます。

## 監査アクション {#audit-actions}

すべての書き込みは `IAuditLogger` を通り、エンティティ種別は `organization`(最後の 2 つは `user`)、操作者は呼び出した管理者の subject です([再確認](#re-checking-a-verified-domain)は `system:domain-recheck` として書き込みます)。

| アクション | 書き込まれるとき | 詳細 |
|---|---|---|
| `organization.created` | 組織が作成されたとき | スラッグ |
| `organization.updated` | 組織が更新されたとき | スラッグ |
| `organization.deleted` | 組織が削除されたとき | スラッグ |
| `organization.member.added` | メンバーが追加されたとき | `user=<userId>` |
| `organization.member.updated` | メンバーのステータスまたはロールが変更されたとき | `user=<userId>` |
| `organization.member.removed` | メンバーが削除されたとき | `user=<userId>` |
| `organization.member.invited` | 招待によって `invited` メンバーシップが作られたとき | `user=<userId>` |
| `organization.member.joined` | メール確認時に `invited` メンバーシップが `active` になったとき(操作者はそのユーザー) | `user=<userId>` |
| `organization.domain_added` | ドメインが申請されたとき | `domain=<domain>` |
| `organization.domain_verified` | ドメインが証明されたとき | `domain=<domain>` |
| `organization.domain_missed` | 検証済みドメインのレコードが初めて見つからなかったとき | `domain=<domain>` |
| `organization.domain_lapsed` | ドメインが失効し、自動でメンバーを受け入れなくなったとき | `domain=<domain>` |
| `organization.domain_recovered` | 再確認で見つからなかったレコードが再び見つかったとき、または検証で失効が解除されたとき | `domain=<domain>` |
| `organization.domain_removed` | ドメインが解放されたとき | `domain=<domain>` |
| `organization.sign_in_rules_set` | サインインルールが設定されたとき | `methods=<ids> tenantPins=<n> hostedDomainPins=<n>` |
| `organization.sign_in_rules_cleared` | サインインルールが削除されたとき | スラッグ |
| `organization.scim_settings_set` | SCIM 設定が設定されたとき | `externalTenants=<issuer/tenant,...> roleMap=<n> defaultRole=<role> groupRoles=<n>` |
| `organization.scim_settings_cleared` | SCIM 設定が削除されたとき | スラッグ |
| `scim.organization_member_added` | SCIM ディレクトリがメンバーを追加したとき | `<userId>` |
| `scim.organization_member_linked` | SCIM ディレクトリがメンバーをリンクしたとき | `<userId>` |
| `organization.backfill` | ドライランではないバックフィル | `organizationsCreated=<n> membershipsCreated=<n>` |
| `user.invited` | 誰かが招待されたとき | ローカル部をマスクしたアドレス(`***@acme.com`) |
| `user.invite_resent` | 招待が再送されたとき | 同上 |

上の行は `AuditEntry`(`Authagonal.Core.Services`)を通します。`AuditEntry` は、その行が対象とする組織を専用のフィールド `OrganizationId` として持ちます。[組織ごとの監査行](#audit-rows-by-organization)を参照してください。`scim.` の行は SCIM の資格情報が操作者で、[組織スコープの SCIM](scim#audit-and-events) はさらに多くの行を書き込みます。

### 組織ごとの監査行 {#audit-rows-by-organization}

`IAuditLogger` には既定のインターフェイスメンバー `LogAsync(AuditEntry entry, CancellationToken ct = default)` があり、6 つのパラメーターを取る `LogAsync(actor, action, entityType, entityId, detail, ct)` へそのまま転送します。`AuditEntry` は `{ Actor, Action, EntityType, EntityId, Detail, OrganizationId }` です。ライブラリが 1 つの組織について書く監査行はすべて、`OrganizationId` を設定してこの新しいメンバーを通ります。対象は、上の `organization.*` アクション(招待の `organization.member.invited` と有効化の `organization.member.joined` を含みます)、`scim.organization_member_added` の行と[組織スコープの SCIM](scim#audit-and-events) のその他の行、そして組織に結び付けられた接続またはトークンの SSO 接続と SCIM トークンの行(`saml_connection.created`、`saml_connection.updated`、`saml_connection.deleted`、`oidc_connection.created`、`oidc_connection.updated`、`oidc_connection.deleted`、`scim_token.created`、`scim_token.revoked`)です。結び付けられていない場合、`OrganizationId` は null です。次の 2 つの行には組織が付きません。多数の組織にまたがる `organization.backfill` と、ユーザーを対象とする `user.invited`(組織自身の行は同じ呼び出しの中で書かれます)です。`user.invite_resent` は保留中の招待の組織の id を持ち、単一の組織が保留中でないときは持ちません。

このメンバーをオーバーライドしたロガーは、組織ごとに行を保存して読み取れます。6 パラメーターのメソッドだけを実装するロガーには、これまでとまったく同じ形で各行が届くため、何も変更しないホストには何の変化もありません。ライブラリ自身は監査行を保存しないので、組織ごとの読み取りはホストのロガーの役目です。ライブラリ自身が保存するものについては、[組織のイベントを読み取る](#reading-an-organizations-events)を参照してください。

## 組織イベント {#organization-events}

自分の側のデータ(シート、課金、誰が何をできるかのキャッシュなど)を組織と同期させておく必要があるホストは、あらゆる変更をライブラリから通知してもらえます。組織、そのメンバーシップ、そのドメインへの変更は、何が引き起こしたかにかかわらず(管理 API、招待とその有効化、自動メンバーシップ、組織スコープのサインイン、SCIM、削除されたアカウントの消去、ホストによる `OrganizationOperations` やストアの呼び出し)、ホスト自身のストアに記録され、そのうえでホストが登録するシンク(sink)に渡されます。ドメインが最後に見つかった、または見つからなかった日時を記録するだけの再確認では、イベントは発生しません。失効とその解除は `organization.updated` になります。

**イベントは、ホストが有効にするまでオフです。** 下の呼び出しがなければ、何も記録されず、デコレートされず、配信されず、テーブルも作成されず、組織はこれまでどおりに動作します。

### イベントを有効にする {#turning-events-on}

`IOrganizationEventSink`(`Authagonal.Core.Services`)を実装し、`AddAuthagonalOrganizationEvents<TSink>` で登録します。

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

**呼び出しの順序が重要です。** `AddAuthagonal`(または `AddAuthagonalCore`)と、ストレージプロバイダーの登録の後で呼び出してください。この呼び出しは、その時点で登録されている `IOrganizationStore` と `IOrganizationMembershipStore`(それぞれ最後の登録。ライフタイムは問いません)をデコレートするため、呼び出しの後に登録されたストアは対象になりません。どちらかのストアが未登録の場合、この順序を示した `InvalidOperationException` をスローし、2 回呼び出した場合もスローします。シンクを scoped として(ディスパッチの 1 巡ごとに新しいスコープで)、構成済みの `OrganizationEventOptions` を singleton として(その存在によって、イベントのルートやほかのコンポーネントがイベントの有効を知ります)、ディスパッチャーをホステッドサービスとして、そしてストレージプロバイダーが登録していない場合に限りインメモリの `IOrganizationEventStore` を登録します。インメモリのストアはプロセスとともにイベントを失うため、イベントを保持するプロバイダーを使ってください([イベントの保存場所](#where-events-are-stored)を参照)。

**組織のストアはリクエストの外でも動作する必要があります。** イベントは、組織のストアがリクエストの外でも同じデータを解決できるホスト向けです。ディスパッチャーはリクエストのないバックグラウンドのスコープでストアを解決するため、現在のリクエストからテナントを選ぶストアでは、エントリが誤ったテナントに対して、またはテナントなしで解決されてしまいます。

`OrganizationEventOptions` には 5 つの設定があり、すべて `TimeSpan` で、すべて正の値でなければならず、`RetryMaxDelay` は `RetryInitialDelay` より短くできません。

| 設定 | 既定値 | 意味 |
|---|---|---|
| `PendingTimeout` | 30 秒 | 通知されたがコミットされなかった書き込みが、ディスパッチャーによってストアの現在の状態から解決されるまでの経過時間 |
| `PollInterval` | 2 秒 | ディスパッチャーが処理待ちを調べる間隔 |
| `RetryInitialDelay` | 1 秒 | シンクが例外をスローしたイベントが再び渡されるまでの待ち時間。同じイベントが失敗するたびに 2 倍になります |
| `RetryMaxDelay` | 5 分 | 1 つのイベントに対する試行の間隔の上限 |
| `Retention` | 30 日 | 配信済みのイベントが、その `OccurredAt` から数えて消去されるまで保持される期間。最小 1 時間 |

`PollInterval` は最大 1 日、ほかの 4 つは最大 36500 日です。それより長い値、および 1 時間未満の `Retention` は登録時に拒否されます。

### イベント {#the-event}

`OrganizationEvent`(`Authagonal.Core.Models`)は次を持ちます。

| プロパティ | 意味 |
|---|---|
| `Id` | 一意で、同じイベントを再配信しても変わりません |
| `Type` | 下の 10 種類のいずれか(`OrganizationEventTypes` の定数) |
| `OrganizationId` | 変更が属する組織。常に設定されます |
| `Version` | 変更後のサブジェクトのバージョン。サブジェクトごとに厳密に増加し、欠番があってもかまいません。[リストア](backup-restore)すると戻ります |
| `OccurredAt` | イベントが持つ状態が、書き込みの後にストアから読み戻された時刻 |
| `Organization` | 組織のフィールド。`organization.*` と `organization.domain.*` のイベントに付きます |
| `Membership` | `UserId`、`Status`、`Roles`、`GroupRoles`。`organization.member.*` のイベントに付きます。有効になるロールは `EffectiveRoles()` が返します |
| `Domain` | `Domain` と `VerifiedAt`。`organization.domain.*` のイベントに付きます |

**サブジェクト**とは、組織(その ID で特定)またはメンバーシップ(組織 ID とユーザー ID で特定)です。バージョンはサブジェクトごとに数えます。組織のイベントは 1 つのカウンターを共有し、各メンバーのイベントはそれぞれ別のカウンターを持ちます。

| `Type` | 発生する場合 | 持つもの |
|---|---|---|
| `organization.created` | 組織が作成されたとき | 変更後の `Organization` |
| `organization.updated` | 組織のフィールドが変わったとき、ドメインが追加されたとき、またはドメインのフィールドが変わったとき（`VerifiedAt` の検証解除や再スタンプを含む） | 変更後の `Organization` |
| `organization.deleted` | 組織が削除されたとき | 削除前の `Organization` |
| `organization.member.invited` | メンバーシップが `invited` になったとき(未存在、`active`、`suspended` から) | 変更後の `Membership` |
| `organization.member.joined` | メンバーシップが `active` になったとき(未存在、`invited`、`suspended` から) | 変更後の `Membership` |
| `organization.member.suspended` | メンバーシップが `suspended` になったとき | 変更後の `Membership` |
| `organization.member.removed` | メンバーシップが削除されたとき、またはディレクトリが `removed` にしたとき | 削除前の `Membership` |
| `organization.member.roles_changed` | 有効になるロール (`EffectiveRoles()`) の集合が変わり、状態は変わらないとき | 変更後の `Membership` |
| `organization.domain.verified` | ドメインの `VerifiedAt` が null から値に変わったとき、または検証済みのドメインが追加されたとき（`organization.updated` も発火します） | 変更後の `Organization` と、検証済みの `Domain` |
| `organization.domain.removed` | ドメインが組織から削除されたとき | 変更後の `Organization` と、削除前の `Domain`(変更後の状態はありません) |

これらはイベントの種類です。監査アクションではありません。`organization.domain_verified` はドメインの検証が書き込む監査行であり、`organization.domain.verified` はイベントです。

変更がどの種類を発生させるかは、1 回のストア書き込みの前後の状態から決まります。状態の変更がロールの変更も伴う場合は、状態のイベントだけが発生し、そのイベントが新しいロールを持ちます。何も変えない書き込みは何も発生させません。ただし例外として、ある書き込みの実行中に別のインスタンスが同じ組織またはメンバーシップに書き込んだ場合、その書き込み自体が何も変えていなくても、保存されている状態を持つイベントを発生させます。別のインスタンスのイベントが最後の情報として残らないようにするためです。組織への 1 回の書き込みで、`organization.updated` とドメインのイベントが一緒に発生することがあります。変更がドメインの検証または削除(と `UpdatedAt`)だけの書き込みは、それらのドメインのイベントだけを発生させ、`UpdatedAt` だけを変える書き込みは何も発生させません。ドメインは名前で対応付けられ、`CreatedAt` と `UpdatedAt` は比較の対象にならない記録用の値です。

### 配信の保証 {#delivery-guarantees}

- **配信の前に記録されます。** イベントは、シンクが知るより前にイベントストアへ書き込まれ、変更そのものが保存されてから初めて引き渡されます。失敗した書き込み、または途中でプロセスが終了した書き込みは、保存された状態が実際に変わっていない限りイベントを生みません。`PendingTimeout` の経過後、ディスパッチャーが組織またはメンバーシップの現在の状態を書き込み前の状態と比べ、異なっていればイベントを記録します。
- **少なくとも 1 回。** イベントは `DeliverAsync` が戻って初めて配信済みと記録されます。例外をスローしたシンクには、待ち時間(`RetryInitialDelay`。`RetryMaxDelay` まで 2 倍ずつ増えます)の後に同じイベントが再び渡され、後続のイベントはその後ろで待ちます。飛ばされるイベントはないため、失われるイベントもありません。ストアは配信済みのイベントを `Retention` の間保持します。
- **コミット順。** イベントは、ストアにコミットされた順に、単一のディスパッチャーによって 1 件ずつ配信されます。クラスタリングが構成されている場合は、リーダーだけが配信します。構成されていなければ、すべてのインスタンスが配信するため、イベントが 2 回配信されることはあっても失われることはありません。
- **2 回配信される可能性があります。** シンクがイベントを受け取った後、配信済みと記録される前のクラッシュ、フェイルオーバー、または 2 つ目のインスタンスによって、同じ `Id` のイベントが再び配信されます。

1 つのサブジェクトに対する同時書き込みには増加するバージョンが割り当てられ、どのイベントがコンシューマーに先に届くかにかかわらず、最も高いバージョンが保存された最新の状態を持ちます。

### コンシューマーでイベントを適用する {#applying-events-in-a-consumer}

`DeliverAsync` は冪等にしてください。すでに適用した `Id` のイベントは飛ばし、サブジェクトごとに、適用した最も高い `Version` の状態を保持します。同じサブジェクトで、より低い、または等しいバージョンのイベントは古い状態であり、何も変えません。こうすれば、イベントが 2 回届いても順序が入れ替わって届いても、コンシューマーは最新の状態になります。バージョンは番号が飛ぶことがあり、バックアップがリストアされない限り増える一方なので、欠けている番号を待たないでください。

**リストアするとバージョンは戻ります。** バックアップをリストアすると、バージョンはほかのデータと一緒に取得時点の値に戻ります。以後の変更はそこから番号が振られるため、保持している最も高いバージョン以下になることがあります。リストアの後は、適用済みバージョンの記録を破棄し、組織とメンバーの現在の状態を読み直してから、次のイベントを適用してください。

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

ここでの `TryAdvanceAsync` はホスト側の独自のメソッドで、サブジェクトの適用済み最大バージョンをアトミックに比較して設定します。削除はその前の状態を持つので、削除として適用し、そのバージョンを記憶しておいてください。そうすれば、後から届くそのサブジェクトの古いイベントが削除を取り消してしまうことはありません。

### イベントの保存場所 {#where-events-are-stored}

各プロバイダーは、`IOrganizationEventStore`(`Authagonal.Core.Stores`)を実装した自前のストアにイベントを保持します。Azure Table Storage は `Authagonal.AzureProvider`、DynamoDB は `Authagonal.AwsProvider`、Postgres と SQLite は `Authagonal.SqlProvider` です。ストアは、保留中のエントリ、サブジェクトごとのバージョンカウンター、配信済みの印を付けたコミット済みイベント、そしてストア全体で共通のコミット順序を保持します。バージョンカウンターは 1 回のアトミックな書き込み(Azure では ETag を確認する更新、DynamoDB では `ADD` を使う `UpdateItem`、SQL では単一の `UPDATE` 文)で増やされ、イベントのコミットは `Id` に関して冪等です。

**テーブルが作成されるのは、イベントが有効にされたときだけです。** 各プロバイダーはイベントストアを組織のストアと並べて登録しますが、ストアのテーブルを作るのは最初に使われたときで、それを行うのはデコレーターとディスパッチャーだけです。`AddAuthagonalOrganizationEvents` を呼び出さないホストには、新しいテーブルも、デコレーターも、ホステッドサービスもありません。独自のストアを持つホストは、インターフェイスを実装し、呼び出しの前に singleton として登録します。

### 組織のイベントを読み取る {#reading-an-organizations-events}

`GET /api/v1/organizations/{id}/events?cursor={cursor}&limit={limit}` は、組織の記録済みイベントを新しい順に(コミットされた順の逆で、`OccurredAt` や `Version` では並べません)、`{ "items": [...], "nextCursor": "..." }` として返します。[メンバーの一覧](admin-api#list-members)と同じ方式でページ分割され、同じ管理者の認可の下にあります。イベントが有効でない場合は `404` を返します。[Admin API](admin-api#list-organization-events)を参照してください。イベントが有効でないときの `404` は、エラー `organization_events_not_enabled` を返します。削除された組織のイベントは、消去されるまで新しい順に読み取れます。`organization_not_found` を返すのは、組織もカーソルもイベントもない id だけです。

## 組織スコープのロール {#organization-scoped-roles}

`OrganizationMembership.Roles` は、ユーザーがその組織の**中で**持つロールを保持します。名前はテナントの既存のロールカタログから取ります。ISV が「Auditor」を一度宣言すれば、各顧客はそれを自分たちの人員に付与します。

```csharp
membership.Roles = ["Auditor", "Site Manager"];
```

`OrganizationMembership.GroupRoles` は、組織の [SCIM グループ](scim#groups)が付与するロールを保持します。`Roles` を保存してもグループのロールが恒久化されないように、別に保持されます。`EffectiveRoles()` はこの 2 つを合わせたもので、この節でロールと言う箇所ではこれが有効になります。

これらは、同じ `roles` スコープによる制限のもとで、ユーザーに直接割り当てられたロールや SCIM グループのメンバーシップによって付与されたロールと合わせて、`roles` クレームに統合されます。リソースサーバーは、ロールがテナント全体で付与されたのか組織ごとに付与されたのかを知る必要はありませんが、`roles` と合わせて `org_id` を読み取る必要は**あります**。同じロール名が、今では「この組織において」という意味を持つからです。

これには 4 つの制約があります。

- **ロールに寄与するのは、明示的に選択された組織だけです。** `organization` パラメーターまたはエントリが 1 つだけのクライアント制限で指定された組織です。`AuthUser.OrganizationId` から引き継がれた組織は何も寄与しません。メンバーシップによる制限にあるのと同じ非対称性です。
- **寄与するのは `active` のメンバーシップだけです。** 招待されたもののまだ受諾していないメンバーや停止されたメンバーは、何も認可しないのとまったく同じく、何も付与しません。
- **ロールが組織をまたぐことはありません。** ロールは選択された組織をキーとするメンバーシップの行から読み取られるため、ある組織で持つロールが別の組織向けに発行されたトークンに届くことはありません。
- **予約済みのプレフィックスは取り除かれます。** `tenant:` または `platform:` で始まるロールは統合の際に除外され、Warning レベルでログに記録されます。メンバーシップの行は顧客のスコープのデータなので、メンバーシップが `tenant:admin` を付与できると、「自分の組織を管理してよい」が「テナントを管理してよい」に変わってしまいます。直接割り当てられたロールと、テナント全体の SCIM グループからロールへのマッピング (組織のグループを読み取ることはありません) は影響を受けません。これらは認証された管理画面を通じてオペレーターが書き込むものであり、それこそがメンバーシップの行が持たない権限だからです。

ロールはリフレッシュのローテーションのたびにメンバーシップの行から読み直されるため、ロールの変更は、有効なセッションにも次のリフレッシュの時点で反映されます。

テナント全体のロールは、組織のロールに置き換えられるのではなく、組織のロールと**統合されます**。`tenant:admin` はポータルの権限であり、組織を選択しても残ります。

### Member、Administrator、AccountOwner {#member-administrator-and-accountowner}

組織に一般のメンバー、管理者、所有者がいるアプリケーションは、独自のロールモデルを持たずに、それらのロールをここで保持します。ロール名 `Member`、`Administrator`、`AccountOwner` は、ほかの組織スコープのロールと同じように `OrganizationMembership.Roles` に書き込まれ、上記の 4 つの規則に従って、その組織にサインインするメンバーの `roles` クレームに入ります。

```csharp
membership.Roles = ["AccountOwner"];
```

ライブラリはこの 3 つの名前に独自の意味を与えません。名前を検証せず、順位付けもせず、一方が他方を含意することもありません。そのため、`Administrator` と `AccountOwner` の両方を持たせたいメンバーには、両方をリストに入れます。各ロールで何を許可するかはリソースサーバーが決めます。管理 API([Admin API](admin-api#update-member))など、どの書き込み元からでもメンバーのロールを変更すると、[イベント](#organization-events)が有効な場合は `organization.member.roles_changed` が発生します。

### 認可時のロール制限付きスコープ {#role-gated-scopes-at-authorize}

`Scope.AllowedRoles` を持つスコープは、そのいずれかのロールを持つユーザーにのみ付与されます。`/connect/authorize` では、コードのトークンが `roles` に載せるロールに対してこの制限が適用されます。つまり、アカウント自身のロールに加え、組織が**明示的に選択された**場合(`organization` パラメーター、組織スコープの SSO 接続、またはちょうど 1 つの組織に制限されたクライアント。[優先順位](#precedence)を参照)に限り、SCIM グループのマッピングが付与するロールと、その組織の `active` なメンバーシップのロールを加えたものです。組織が選択されていない場合、この制限はアカウント自身のロールだけを参照します。したがって、`Administrator` または `AccountOwner` に制限されたスコープは、リフレッシュ時と同じように、認可時にも、選択された組織でそのロールを持つメンバーに付与されます。同じ 4 つの規則が適用されます。`AuthUser.OrganizationId` から引き継がれた組織は何も寄与せず、招待中または停止中のメンバーも何も寄与せず、無効化された組織やクライアントが使用できない組織も何も寄与せず、予約済みプレフィックスを持つロールは取り除かれます。2 番目の規則には 1 つ例外があります。[自動メンバーシップ](#verified-domains-and-automatic-membership)がサブジェクト解決時に参加させるユーザーの、存在しない、または `invited` のメンバーシップは、参加後の行が持つロール（行がなければなし、招待済みなら提示されたロール）を数えます。これはメモリ上で計算され、書き込まれないため、ゲートとトークンが食い違うことはありません。

この参照は読み取りだけを行います。アカウント自身のロールだけでは、要求されたスコープが 1 つ以上失われる場合にだけ実行されるため、スコープに組織のロールを挙げていないホストは、余計な読み取りをせず、違いも見えません。書き込み、拒否、例外のスローは決して行いません。自動メンバーシップと各種の拒否は、これまでどおりサブジェクトの解決の時点に残ります。それでもユーザーに資格がないスコープは除外され、要求されたスコープが 1 つも残らなければ `access_denied` で拒否されます。[デバイスフロー](#device-flow)には `organization` パラメーターも SSO 接続もありませんが、ちょうど 1 つの組織に制限されたデバイスクライアントはその組織を選択します([優先順位](#precedence)を参照)。そのため 2 つのデバイスの制限(承認画面と承認そのもの)では、認可時と同じように、承認者のロールに、SCIM グループのマッピングが付与するロールと、その組織での `active` なメンバーシップのロールが加わります。制限のない、または複数の組織を指定するデバイスクライアントは組織を選択せず、その制限はアカウント自身のロールだけを見ます。

## 認可リクエストでの組織の選択 {#selecting-an-organization-on-an-authorization-request}

組織のスラッグまたは ID を指定して `organization` を送信します。

```http
GET /connect/authorize
  ?client_id=mobiom-web
  &response_type=code
  &redirect_uri=https://audit.example.com/callback
  &scope=openid%20profile
  &organization=international-sos
  &code_challenge=...&code_challenge_method=S256
```

値は `^[A-Za-z0-9._~-]{1,200}$` (RFC 3986 の非予約文字の集合) に一致しなければならず、それ以外は `invalid_request` になります。どのように解決されるかは、大文字小文字によって決まります。

- **大文字を 1 文字でも含む → ID としてのみ、完全一致で解決されます。** スラッグは小文字のみなので、そのような値はスラッグではあり得ません。それでも小文字に変換してスラッグのインデックスに問い合わせると、「この ID を小文字にしたものを自分のスラッグとする組織はあるか?」と尋ねることになり、もしあれば、ID を指定した呼び出し側に別の顧客が渡されてしまいます。
- **すべて小文字 → まずスラッグ、次に ID。** どちらの可能性もあり、リライングパーティーが通常送るのはスラッグです。ストアは ID とスラッグが同じ値を共有することを許さないので、曖昧さはありません。

`org_slug` と `org_id` も別名として受け付けます。どちらも他のプロバイダーで実際に使われており、このサーバーが選ばなかったほうを黙って無視するよりは、両方を受け付けるほうがよいからです。*異なる*組織を指す 2 つを送ると、`invalid_request` で拒否されます。そのリクエストは 2 つの意味を持っており、サーバーがどちらを選んでも、リライングパーティーにはもう一方を伝えたことになってしまうからです。3 つのいずれかを繰り返して指定すると、`redirect_uri` と同じ理由で拒否されます。

認可 URL 全体が `returnUrl` として運ばれるため、このパラメーターはログイン UI を往復しても失われません。また、[プッシュ型認可リクエスト](par) でも追加の作業なしに機能します。PAR エンドポイントは渡されたすべてのフィールドを保存し、`/connect/authorize` はクエリの代わりにプッシュされたペイロードを読み取るからです。

### 優先順位 {#precedence}

組織は次の順序で解決されます。

1. **リフレッシュでは、グラントの発行対象となった組織。**
2. **[組織スコープの SSO 接続](self-service-sso#organisation-scoped-connections) がこのセッションを認証した組織。** この中で、呼び出し側が主張したものではなく*証明された*唯一のソースです。ユーザーは、ただ 1 つの組織に属する IdP でサインインしたからです。別の組織を指定したリクエストは、黙ってその組織のトークンを発行されるのではなく、`access_denied` で拒否されます。
3. **`organization` パラメーター。**
4. **エントリを 1 つだけ持つ場合の `OAuthClient.RestrictedToOrganizationIds`。** 顧客ごとのアプリケーションは登録時に一度だけ自分の組織を指定し、そのリライングパーティーはパラメーターをまったく送りません。顧客ごとに 1 インスタンスの製品の多くが求めるのはこの形です。
5. **`AuthUser.OrganizationId`**: アカウント自身に保存されている組織。

ルール 1～4 は*明示的な*選択であり、メンバーシップの条件を満たす必要があります。ルール 5 はメンバーシップを要求しません。アカウントのレコード自体が所属の主張であり、2 つ目の主張を要求すると、対応する組織が作成された瞬間に既存のユーザー全員が締め出されてしまうからです。`suspended` または `removed` のメンバーシップはレコードより優先されます。`invited` は優先されないため、削除で消去されていないアカウントの `OrganizationId` は、招待中の人にも引き続き有効です。`suspended` または `removed` のメンバーは `AuthUser.OrganizationId` から何も引き継がず (トークンに `org_id` は含まれません)、管理 API または `OrganizationOperations` でメンバーシップを削除すると、アカウントの `OrganizationId` がその組織を指している場合はそれも消去されます。削除された行は、一度も存在しなかった行と区別できないためです。`IOrganizationMembershipStore` を通じてメンバーシップの行を直接削除するホストは、このフィールドを自分で消去する必要があります。

メンバーを削除すると、削除で取り除いたものがアカウントに記録されます。その人のメンバーシップが再び `active` になると (メンバー API や組織のディレクトリでの追加、そこでの有効化、検証済みドメインや組織自身の接続でのサインインによる参加、招待の承諾のいずれでも)、その後アカウントに別の値が設定されていない限り、`OrganizationId` が元に戻ります。`invited` または `suspended` として追加し直した場合、そのときまでフィールドは空のままで、記録は保持されます。停止はその停止がある組織にだけ適用されます。1 つの従来の値が 2 つの組織を指す場合、どちらかの有効なメンバーシップがあればアカウントはその値を持ち続けられ、もう一方からその人を削除しても値は残ります。同じ人の追加と削除が同時に実行された場合、このフィールドは最後に残ったメンバーシップに従います。メンバーシップが残らなければ、アカウントに組織は残りません。2 つの組織を指していた従来の値が、両方からの削除で取り除かれた場合は、どちらか一方に再び追加すれば元に戻ります。

この記録はアカウントのカスタム属性です。アカウントがこの記録を保持するのは、その人が直近に削除された 20 の組織についてです。それより古い組織では、再び追加しても何も復元されず、そのディレクトリによる作成は `409` になります。アカウントのカスタム属性に記録を入れる余地がない場合 (保存される JSON で 32,500 文字超。非 ASCII 文字は書き込まれる 6 文字のエスケープとして数えます。フィールド暗号を使う Azure Table では 24,000 文字超) も同じです。削除は記録なしで行われ、警告がログに出力されます。その場合も `OrganizationId` は消去され、再び追加しても元に戻りません。削除で取り除かれた値がもうその組織を指さない場合 (表示名によって従来の値と対応づけられていた組織の名前がその後変更された場合など) は、アカウントには代わりに組織の ID が設定されます。

組織を返す[プロビジョニング](provisioning)アプリは、その組織を割り当てていることになります。`OrganizationId` を持たないアカウントはアプリが返した組織を受け取ります。また、そのユーザーをまだプロビジョニングしていないアプリには、たとえばそのアプリを必要とするクライアントが初めて認可されるときなど、後からでも問い合わせが行われます。そのため、削除されたメンバーに対してアプリが組織を返し続けると、タグが元に戻ります。そちらでもメンバーを削除してください。

誰も認証していない段階 (ホームレルムの判定、ログインページのプロバイダー一覧、`/sso-check`) ではユーザーもグラントも存在しないため、ルール 3、ルール 4、そして `ITenantContext.OrganizationId` だけで解決されます。[組織スコープの接続](self-service-sso#organisation-scoped-connections) を参照してください。

## クライアントを組織に制限する {#restricting-a-client-to-an-organization}

```csharp
client.RestrictedToOrganizationIds = ["org_7f3a"];
```

各エントリは組織 ID の形式 `^[A-Za-z0-9._~-]{1,200}$` に一致しなければなりません。空または不正な形式のエントリに対して、管理 API は `400 invalid_request` を返します。どの `organization` パラメーターでも送信できない ID を列挙した制限は何にも一致せず、何にも一致しない制限はすべてのリクエストを拒否するからです。`null` のリストは空に正規化されます。

空 (既存のすべてのクライアントがこれです) は制限なしを意味します。組織がリストにないリクエストは `access_denied` で拒否されます。エントリが 1 つのリストは、前述のルール 4 により選択も兼ねます。複数のエントリを持つリストは制限はしますが選択はしません。リクエストはそのうちの 1 つを指定しなければならず、指定しなければ `account_selection_required` で拒否されます。

## ログインページでの組織 {#organizations-on-the-login-page}

誰もサインインしていない段階ではユーザーが存在しないため、ログインページは、どの組織向けのページかをリクエストそのものから判断する必要があります。`PreAuthOrganizationResolver` は、ログインページについて次の順序でこれを行い、組織を特定した最初のルールが採用されます。

1. **権威あるホストの固定。** ホストがリクエストのドメインを 1 つの組織に固定し、その固定を権威あるものとして示している場合です ([ホストを組織に固定する](#pinning-a-host-to-an-organization)を参照)。存在する組織を指さない固定 (削除された組織など) は固定として扱われません。解決は次のルールへ進みます。ログインページではこれは何も記録されずに行われ、警告がログに記録されるのは `/connect/authorize` と `/connect/par` での強制の場合だけです。
2. **`/accept-invite` の場合に限り、`organization`。**
3. **認可リクエストの組織**: `returnUrl` のクエリにある `organization`、`org_slug`、`org_id`、またはその `request_uri` が指すプッシュ済みリクエストの内部にあるもの。後者の場合、そのリクエストのパラメーターとクライアントが外側のものに置き換わります。
4. **有効なクライアントの `RestrictedToOrganizationIds` にある唯一のエントリ。**
5. **権威のない固定**。最後に評価されます。

すべての名前は、[認可リクエストで組織を選択する](#selecting-an-organization-on-an-authorization-request)と同様に、まずスラッグとして、次に ID として解決されます。この解決では組織が有効かどうかは確認しません。そのため、無効化された組織のログインページもブランディングを表示しますが、認可エンドポイントは引き続きその組織を拒否します。失敗はすべて「組織なし」として扱われ、エラーページになることはありません。

### ホストを組織に固定する {#pinning-a-host-to-an-organization}

ホストは、`ITenantContext.OrganizationIdIsAuthoritative` (既定値が `false` の既定インターフェイスメンバー) から `true` を返すことで、リクエストに対して解決した組織を権威あるものとして示します。固定が権威あるものになるのは、これが `true` で、かつ `OrganizationId` が空でない場合に限られます。どちらも設定しないホストはこれまでどおり動作し、固定は上記のルール 5 のとおり最後に評価されます。

スタンドアロンサーバーにコードは不要です。`Organizations:PinnedHosts` の下で、各ホスト名を組織の **ID** (スラッグではありません) に対応付けます。

```json
{
  "Organizations": {
    "PinnedHosts": {
      "login.acme.example": "org_7f3a"
    }
  }
}
```

ファイルを使わない場合:

```bash
# environment
Organizations__PinnedHosts__login.acme.example=org_7f3a

# command line
--Organizations:PinnedHosts:login.acme.example=org_7f3a
```

ホストはリクエストのホスト名と大文字小文字を区別せずに比較され、ポートは無視されます。一致するエントリは `OrganizationId` を設定し、それを権威あるものにします。エントリもセクションもない場合は何も変わりません。どの組織も指さない ID は宙に浮いた固定であり、上記のとおり扱われます。

### 権威ある固定が強制すること {#what-an-authoritative-pin-enforces}

権威ある固定の下では、`/connect/authorize` と `POST /connect/par` (他のエンドポイントは対象外) が固定された組織に制限されます。

- 組織を指定しないリクエスト (`organization`、`org_slug`、`org_id` のいずれもない) には、`organization=<固定された ID>` が追加されます。通常はクエリに、PAR ではフォーム本文に追加されます。`request_uri` を含む認可リクエストでは、ピンはそれが指す保存済みリクエストのパラメーターに適用されます。組織を指定していなければ固定された組織で再開され、別の組織を指定していれば後述のとおり拒否されます。これらのパラメーター名は大文字と小文字を区別せずに照合されます。
- 固定された組織を (スラッグまたは ID で) 指定するリクエストは通ります。
- それ以外の組織、または存在しない組織を指定するリクエストは拒否され、リダイレクトされることはありません。

```http
HTTP/1.1 400 Bad Request
Cache-Control: no-store

{"error":"access_denied","error_description":"The requested organization is not available on this domain."}
```

- PAR は、本文が `application/x-www-form-urlencoded` の場合にのみ読み取られ、それ以外の本文は拒否されます。宣言された長さが 32 KiB を超える場合はエンドポイントに任され、413 が返ります。長さが宣言されていない本文は 32 KiB まで読み取られ、それを超えると拒否されます。本文は読み取り後に元に戻されます。

組織が選ばれた後にエンドポイントがすでに行っていた拒否 (メンバーシップがない、クライアント制限、無効化された組織) は変わりません。

### 組織のブランディング {#organization-branding}

`Organization.BrandingJson` は、`OrganizationBranding.Merge(JsonObject tenantBranding, Organization organization, ILogger logger)` によって、下にあるブランディングの上にフィールド単位でマージされます。ログインページでは、それはテナントのブランディングと、ページにあればその上に重ねたクライアントの[ブランディングセット](branding#branding-sets)です。新しい `JsonObject` を返し、入力は変更しません。ルールは次のとおりです。

- null または存在しないキーは、下の値を継承します。
- 不明なキーは無視されます。キーは大文字小文字を区別せずに照合されます。
- キーに対して JSON の種類が誤っている値は、そのキーに限って下の値が維持されます。
- `languages` は下のリストを置き換えます。マージはされません。
- 不正な形式、または JSON オブジェクトではない `BrandingJson` は、何も変更しません。
- `showRegistration` は組織では設定できません。常に下の値が維持されます。

組織が設定できるキーは、ログインアプリのブランディングオプション ([ブランディング](branding)を参照) と、5 つのメールの色 (`emailBg`、`emailHeaderColor`、`emailCardBg`、`emailFooterColor`、`emailLogoBg`) です。

### ログインのブートペイロード {#the-login-boot-payload}

`LoginBootPayloadBuilder` はログインページ向けの解決を 1 回行い、`{ branding, providers, organization }` を返します。マージ済みのブランディング (テナントのもの、次にクライアントの[ブランディングセット](branding#branding-sets)、次に組織のもの)、その組織のプロバイダー一覧、そして `{ id, slug, name }` または `null` としての `organization` です。`MapAuthagonalLoginFallback()` は、このペイロードを `<script type="application/json" id="authagonal-boot">` として `</head>` の直前にインラインで埋め込んだログインアプリの `index.html` を返します。スタンドアロンサーバーはこれを呼び出します。[ブランディング](branding#organisation-name)を参照してください。

## クレーム {#the-claims}

ID トークンとアクセストークンの両方に、次のクレームが含まれます。

| クレーム | 値 | スコープ |
|---|---|---|
| `org_id` | `Organization.Id` | なし。サブジェクトが組織を持つ場合は常に存在 |
| `org_slug` | `Organization.Slug` | なし。組織が実在するレコードである場合は常に存在 |
| `org_name` | `Organization.DisplayName` | `profile` |

**`org_id` と `org_slug` は、意図的にスコープで制限していません。** これらはプロファイルのデータではなく認可のコンテキストです。トークンがどの顧客のために動作してよいかを示すものであり、複数の顧客を扱うリソースサーバーが最初に確認する情報です。それは名前が必要かどうかを判断する前であり、多くの場合、プロファイルをまったく要求していないトークンに対して行われます。`profile` による制限のもとでは、`openid` だけを要求した API 専用のクライアントは組織を含まないトークンを受け取り、それは「どこにも属さない」と読めてしまいました。リソースサーバーは正当な呼び出し側を拒否するか、トークンをスコープなしとして扱い、それを使ってすべての顧客のデータを提供してしまいます。2 つ目の失敗はエラーとして表に出ず、問題になるのはこちらです。

これらを制限なしで出しても、クライアントが既に確定させていない情報は何も開示されません。クライアントはその組織を選んだか、1 つの組織に制限されているかのどちらかだからです。`org_name` は表示用の情報であり、それに基づいて認可を行うべきではないので、`profile` による制限を維持しています。

組織を持たないアカウントでは 3 つのいずれも出力されないため、以前に組織のクレームを含んでいなかったトークンは、今も何も含みません。

3 つはいずれも予約されています。どのスコープの `UserClaims` リストも、どのカスタムユーザー属性も、これらを生成したり上書きしたりすることはできません。これが最も重要なのは `org_slug` です。これは、リライングパーティーが自分がサービスを提供している顧客のインスタンスと比較する安定したキーだからです。自己申告できてしまえば、その比較の答えを申告者が決めることになります。

どのレコードにも解決されない組織 ID を持つアカウントは、`org_id` だけを出力します。`org_slug` がないことは「スラッグが存在しない」ことを意味し、「伏せられている」ことを意味することはありません。

**アプリケーションで `org_id` を検証してください:**

```csharp
var orgId = User.FindFirst("org_id")?.Value;
if (!string.Equals(orgId, ThisInstanceOrganizationId, StringComparison.Ordinal))
    return Results.Forbid();
```

## UserInfo、イントロスペクション、トークン交換 {#userinfo-introspection-and-token-exchange}

**`/connect/userinfo`** は、`org_id`、`org_slug`、`org_name`、`roles` を、ユーザーのレコードではなく**提示されたトークン**に基づいて返します。`org_id` と `org_slug` は、トークンが含んでいて、その組織が今もその人にとって有効である場合 ([更新](#refresh)を参照) に、トークン自体で制限していないのと同じ理由により、スコープの制限なしに返されます。`org_name` には `profile` が必要です。ユーザーが複数の組織に所属し得る以上、正しい答えを出せるソースはこれしかありません。アカウントが持つのは 1 つの既定値ですが、トークンはグラントが実際に発行された対象の組織を示しているからです。プロファイルのフィールド (`email`、`name`、`phone_number`) は引き続き最新の値です。それらはサブジェクトの現在の詳細であり、UserInfo の本来の目的はそれを返すことだからです。

そのため、アカウントのタグを付け替えても、既に発行されたトークンについて UserInfo が返す内容は変わりません。また、組織 B にサインインしたユーザーが、ID トークンに B を入れたのと同じサーバーから `org_id` A を告げられることは決してありません。

**`/connect/introspect`** は、トークンが含んでいて、その組織が今もその人にとって有効である場合に `org_id` と `org_slug` を含めます。JWT を自分で検証するリソースサーバーはトークンからこれらを読み取り、代わりにイントロスペクションを行うリソースサーバーも今では同じ答えを得られます。

**RFC 8693 のトークン交換**は、サブジェクトトークンの `org_id`、`org_slug`、`org_name` を交換後のトークンに引き継ぎ、**交換を行う**クライアントの `RestrictedToOrganizationIds` をそれらに対して適用します。1 つの顧客にサービスを提供するために登録されたクライアントは、別の顧客のトークンを交換できず、組織をまったく含まないトークンも交換できません。`org_id` はスコープで制限されていないため、このチェックは `profile` スコープなしで発行されたリソースサーバー用のトークンでも機能します。以前の制限のもとでは、そのようなトークンは帰属のないものに見え、制限されたクライアントは自分自身のトラフィックを拒否されていました。拒否は `invalid_target` で、この経路での他のターゲットポリシーによる拒否と同じです。交換は既存のセッションを投影したものであり、自分が代理として動作している組織を落とした投影は、範囲が狭まったものではなく、帰属のないものになってしまいます。ホストの `ITokenExchangeSubjectTransformer` は、交換を意図的に別の組織に結び付け直すこともできます (コンテキストに結び付いた交換はそのためのものです) が、その場合は明示的にそうする必要があります。

トランスフォーマーがバインドする組織、つまりサブジェクトに設定され、トランスフォーマーに渡された時点でサブジェクトが持っていた組織とは異なる組織は、その人にとって有効かどうかではなく、ホストの判断によるものです。交換後のトークンは、そのことを `org_bound_by_host` クレームに記録します。`/connect/userinfo` と `/connect/introspect` は、そのようなトークンの組織を、上で説明したメンバーシップの確認を行わず、トークンに書かれたとおりに返します。組織がメンバーシップを必須とし、その人がそれを持っていない場合や、その ID の組織レコードがない場合も同じです。**バインドした組織を終了させる責任はホストにあります**。メンバーシップや組織に何をしても、すでに発行されたトークンについての応答からは外れず、そのトークンは失効するか取り消されるまでその組織を示し続けます。カスタム属性、スコープのクレーム、トランスフォーマーの属性、クライアントのいずれも、このクレームをトークンに付けたり外したりすることはできず、どちらのエンドポイントもこのクレームを返しません。トランスフォーマーが組織を変えなかった場合、このクレームは設定されません。バインドする組織のスラッグと名前は、トランスフォーマーが設定します。渡されたときのまま残した `org_slug` や `org_name` は、交換後のトークンには含まれません。これは値で判断されるため、バインドした組織の名前が渡された組織とまったく同じ場合、トークンに `org_name` は入りません。ロールとグループは、バインド元から外れた組織で持っていたものも含めて渡されたまま残るため、別の組織をバインドするトランスフォーマーは自分でそれらを設定します。そのようなトークンをさらに交換しても、クレームは引き継がれません。他のサブジェクトトークンと同じくメンバーシップが読み直されるため、その人にとって有効でない組織は、トランスフォーマーが再びバインドしない限り、そこで外れます。

交換で組織について得られるのは、その時点でサブジェクトトークンをリフレッシュした場合に得られるものだけなので、メンバーシップは改めて読み取られます。その後、本人が組織で停止または削除された場合、組織が無効化または削除された場合、あるいは組織がトークンにメンバーシップを必須としていて本人がもうメンバーでない場合、新しいトークンは `org_id`、`org_slug`、`org_name` を持たず、組織に制限されたクライアントは `invalid_target` で拒否されます。アカウントがもう持っていないロールとグループは含まれず、もう持っていないロールだけに開かれたスコープも含まれません。そのようなスコープを指定したリクエストは `invalid_scope` で拒否されます。この確認は `IOidcSubjectResolver.ResolveExchangeStandingAsync` です。ライブラリのユーザーストアのリゾルバーはこれを実装しています。独自のリゾルバーを持つホストも実装してください。実装しない場合、交換はこれらのクレームを確認せずにサブジェクトトークンからコピーします。

## リフレッシュ {#refresh}

グラントの発行対象となった組織は、リフレッシュのローテーションのたびに引き継がれ、そのたびに再チェックされます。そのため、次の 3 つは、リフレッシュの有効期間が尽きるのを待たずに、次のローテーションで反映されます。

- メンバーシップの削除または停止
- 組織の無効化 (`Enabled = false`)
- クライアントの `RestrictedToOrganizationIds` の縮小

**いずれもリフレッシュを拒否しますが、グラントを失効させるものはありません。** 提示されたリフレッシュトークンは消費されず、ファミリーもそのまま残ります。そのため、条件が続く間はチェーンを拒否し続けられ、条件が解消された瞬間に再開します。メンバーシップを復元したり組織を再び有効にしたりすれば、新たなサインインなしにセッションが戻ります。グラントは自身の絶対的な有効期間に従って期限切れになります。これは無効化されたユーザーと同じ形で、そのユーザーのリフレッシュは `IsActive` が false の間は拒否されます。

3 つのうち 1 つ目には例外があります。[`RequireMembershipForTokens`](#turning-the-membership-gate-off) をオフにした組織は、メンバーシップを理由に何も拒否しません。その組織が明示的に選択されていた場合、その後に停止または削除された人についても、新しいトークンとリフレッシュは引き続きその組織を示します。ただし、メンバーシップのロールは含まれません。`/connect/userinfo` と `/connect/introspect` は、`suspended` または `removed` の行が記録されている間はその組織を省きます。行を削除する形で削除した後は、引き続きその組織を返します。

実際にセッションを終わらせるには、グラントを失効させてください。リフレッシュトークンを指定した `POST /connect/revocation`、またはホスト側の `GrantRevocation` を使います。組織の無効化は制限であり、失効ではありません。

アカウントの組織を引き継いだだけのグラントは、代わりにローテーションのたびに組織が導き直されるため、アカウントのタグの付け替えは引き続き反映されます。停止や削除も同様です。リフレッシュは成功し、新しいトークンに `org_id` は含まれません。2 つ以上の組織に制限されたクライアントは例外です。推定できる組織が残っていないと、それらの中から選ぶ手がかりがないため、その状態が続く間、リフレッシュは `400 invalid_grant` で拒否されます。

すでに発行されたアクセストークンは、停止や削除によって変わりません。トークンを自分で検証するリソースサーバーは、失効するまでトークンから `org_id` を読み取ります。`/connect/userinfo` と `/connect/introspect` は、トークン交換と同じくメンバーシップを読み直し、その組織がその人にとって有効でなくなると `org_id`、`org_slug`、`org_name` を省きます。ただし、ホストがその組織を[トークン交換でバインドした](#userinfo-introspection-and-token-exchange)場合を除きます。トークンはその人に対しては有効なままです。削除されたアカウントの場合、userinfo はトークンを拒否し、イントロスペクションは引き続きアクティブと返しますが、同じ条件で `org_id` と `org_slug` を省きます。ホストに独自の `IOidcSubjectResolver` がある場合は、そこに `ResolveExchangeStandingAsync` を実装してください。このメソッドがないと、userinfo とイントロスペクションは、その人が組織で停止されたり組織から削除されたりした後でも、トークンに指定された組織を返します。

**組織の切り替えは、リフレッシュではなく新しい認可リクエストです。** 別の `organization` を指定して再び `/connect/authorize` を送信してください。既存のセッションが再利用されるので 2 度目のサインインは不要で、新しいグラントが始まります。リフレッシュエンドポイントで組織が変わることは期待しないでください。リフレッシュエンドポイントにはユーザーエージェントも同意もなく、グラントには、発行対象の組織について承認されたスコープが記録されているからです。

## メンバーシップによる制限をオフにする {#turning-the-membership-gate-off}

```csharp
organization.RequireMembershipForTokens = false;
```

既定ではオンです。アクセスのためではなく、ブランディングやルーティングのために組織を使うデプロイメントではオフにしてください。その場合、組織を指定できる人なら誰にでも、その組織のトークンが発行されます。メンバーシップが参考程度でしかない組織は境界ではありません。この選択は熟慮のうえで行ってください。

## ホストのフックから発行を拒否する {#refusing-an-issuance-from-a-host-hook}

`IAuthHook.OnTokenIssuingAsync` は、`authorization_code`、`refresh_token`、`device_code` の各グラントが何かを発行する直前に、解決されたサブジェクトとともに呼び出されます。

```csharp
public Task OnTokenIssuingAsync(TokenIssuanceContext context, CancellationToken ct = default)
{
    if (IsOffboarded(context.SubjectId, context.ClientId))
        throw new InvalidOperationException("This account is being offboarded.");
    return Task.CompletedTask;
}
```

例外をスローすると、発行は `access_denied` で拒否され、例外のメッセージが `error_description` になります。代わりに `ProtocolTokenException` をスローすると、独自の OAuth エラーを指定できます。リフレッシュの経路では、この制限はローテーションの**前**に実行されるため、拒否しても提示されたリフレッシュトークンは消費されず、ファミリーもそのまま残ります。「今は駄目」は「このセッションを終わらせる」ではありません。

これは既定のインターフェイスメンバーなので、オーバーライドしていない既存の `IAuthHook` は影響を受けません。2 つのエージェント向けの発行 (`client_credentials` とトークン交換で、いずれもエージェントプロファイルを伴うもの) では、以前とまったく同じように呼び出されます。

## 拒否 {#refusals}

| 条件 | エラー |
|---|---|
| 2 つのセレクターが異なる組織を指している | `invalid_request` |
| いずれかのセレクターが繰り返されている | `invalid_request` (`redirect_uri` には返さず、直接通知される) |
| 指定された組織が存在しない | `access_denied` |
| 組織が無効になっている | `access_denied` |
| クライアントがこの組織に対して許可されていない | `access_denied` |
| ユーザーが有効なメンバーではない (明示的な選択) | `access_denied` |
| クライアントが複数の組織にサービスを提供しており、リクエストがどれも指定していない | `account_selection_required` |

## デバイスフロー {#device-flow}

デバイスグラントにはパラメーターを運ぶ認可リクエストがないため、クライアントの制限、次にアカウントの既定値へとフォールスルーします。1 つの組織に固定する必要のあるデバイスクライアントは、エントリが 1 つだけの `RestrictedToOrganizationIds` で登録してください。

## 既存のデプロイメントのアップグレード {#upgrading-an-existing-deployment}

組織が存在するまでは何も変わりません。レコードがなければ、次のようになります。

- どのリクエストも組織を選択できません。
- メンバーシップによる制限は働きません。
- 旧来の `OrganizationId` を持つアカウントは、これまでとまったく同じく、ユーザーのレコードから `org_id` を出力し続けます。
- 組織を持たないユーザーのトークンには、3 つのクレームのいずれも含まれません。
- 認可時のロール制限付きスコープは、これまでどおりアカウント自身のロールだけに対してフィルタリングされます。
- ホストが `AddAuthagonalOrganizationEvents` を呼び出すまで、組織のイベントは記録も配信もされず、そのためのテーブルも存在しません。

以前のバージョンで削除されたメンバーシップでは、アカウントの `OrganizationId` がそのまま残っています。そのようなアカウントは、メンバーシップを一度も持たなかったアカウントと区別できません。その組織を持たないようにするには、メンバーシップを `suspended` として追加し直してください。

組織を作成したら、クライアントやリライングパーティーをその組織に向ける**前に**メンバーシップを付与してください。明示的な選択には有効なメンバーシップが必要であり、ユーザーのレコードはあってもメンバーシップのない顧客は拒否されます。

サインインルールと登録ドメインは、構成するまでオフです。構成しなければ、すべてのサインイン、登録、パスワードリセットはこれまでと同じように応答し、セッションの `sign_in_method` クレームはどのトークンも変えず、以前に保存された組織や接続はルールも登録ドメインもないものとして読まれます。
