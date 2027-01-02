---
layout: default
title: ユーザーのアップグレード
locale: ja
---

# ユーザーのアップグレード (パスワードのないアカウントの引き継ぎ)

パスワードを持たない状態で始まるアカウントがあります。

- 共有リンクを開き、フェデレーションのログインによってジャストインタイムで作成された**ゲスト**
- SSO のサインインや組織への招待によって **JIT プロビジョニング**されたユーザー
- **SCIM** で送り込まれたディレクトリのユーザー

いずれも実在する Authagonal のユーザー (安定した ID を持ち、通常は下流でのアクセスもすでにプロビジョニングされています) であり、ローカルの資格情報を持っていないだけです。そのユーザーの入り口は、フェデレーション、リンク、または招待*でした*。

そうしたユーザーを**アップグレード**すると、ユーザーはファーストパーティのパスワードを設定できるようになり、通常は同時に製品との関係も格上げされます (ゲスト → 一般メンバー、試用 → 有料、「組織を作成する」)。Authagonal はこれを、正式なオプトインのフローとして提供しています。本人が同じメールアドレスで登録し直し、その受信トレイを管理していることを証明すると、その**既存の**アカウントが*その場で*引き継がれます (ユーザー ID は変わらないため、それまでのアクセスはすべて維持されます)。その間に、アプリは必要なアップグレードの処理を実行します。

> これは意図的に「パスワードのリセット」とは別のものにしています。パスワードのリセットは資格情報を持つアカウントを前提とし、リセットリンクをメールで送ります。引き継ぎは*資格情報のない*アカウントを資格情報のあるアカウントに変え、プロビジョニングを再実行するため、下流は格上げに対応できます。

## 使う場面 {#when-to-use-it}

下流の製品が「フェデレーションアイデンティティのメールアドレスで誰かが登録すること」を正当なアップグレードの経路として扱う場合に、引き継ぎのフローを有効にします。典型的なのは、共有リンクのゲストが本物のアカウントを作成しようと決めた場合です。デプロイにそのような経路がない場合は、無効のまま (既定) にしてください。その場合、既存のメールアドレスはすべて重複として扱われ、登録は通常の列挙に中立なレスポンスを返します。

## 1. 有効にする
{: id="1-enable-it"}

引き継ぎは、`Auth` 設定セクション (`AuthOptions` にバインドされます) の 1 つのオプトインのオプションで制御されます。

```json
{
  "Auth": {
    "AllowPasswordlessAccountClaim": true,
    "ClaimAllowedAttributeKeys": ["org_name", "plan"]
  }
}
```

- **`AllowPasswordlessAccountClaim`** (既定値 `false`): フローを有効にします。
- **`ClaimAllowedAttributeKeys`** (既定値は空で、予約されていないすべてのキーを許可): 引き継ぎがアカウントに持ち込めるカスタム属性のキーの許可リストです ([アップグレードのコンテキストを渡す](#4-pass-upgrade-context-safely)を参照)。引き継ぎで任意の属性を注入できないよう、プロビジョナーが想定するキーを列挙してください。名前に反して、同じリストは通常のセルフサービス登録の `customAttributes` も絞り込みます。

フラグが無効の場合、既存のメールアドレスは重複です。有効の場合、既存の**資格情報のない**アカウント (`PasswordHash` がないもの) を引き継げるようになります。すでにパスワードを持つアカウントには**決して**手を付けません。登録し直しで本物の資格情報を上書きすることはできません。

## 2. 引き継ぎの全体の流れ
{: id="2-the-claim-end-to-end"}

ユーザーは、引き継ぎたいアカウントのメールアドレスで、通常の登録エンドポイントを呼び出します。

```bash
# 1. The user re-registers with the SAME email as their guest/SSO/invite account.
curl -X POST https://auth.example.com/api/auth/register \
  -H "Content-Type: application/json" \
  -d '{
    "email": "grace@acme.com",
    "password": "a-strong-passphrase",
    "customAttributes": { "org_name": "Acme Inc" }
  }'
# → 201 Created (enumeration-neutral: the same response a brand-new signup returns)
```

レスポンスは `{ "success": true, "userId": "..." }` を含む `201` です。引き継ぎの経路では `userId` は本物のアカウント ID ではなく使い捨ての値なので、レスポンスから引き継ぎとまったく新しい登録を見分けることはできません。

この時点では、まだ何も有効になっていません。サーバーは引き継ぎとその属性を**仮置き**し、新しい確認リンクをメールで送ります。ユーザーはそれを開きます。

```
GET https://auth.example.com/api/auth/confirm-email?token=<from the email>
```

この `GET` は、ワンクリックの確認ページを表示するだけです (そのため、URL を取得するメールスキャナーやリンクのプリフェッチャーがトークンを消費することはありません)。そのページで**ボタンを押す**と `POST /api/auth/confirm-email` が送信され、これによってアドレスが証明され、アップグレードが実行されます。

登録と一緒に送られたパスワードは設定**されません**。姓と名も同じです。ボタンを押す人が登録した人であるとは限らず、ページにはどちらも表示されないためです。代わりに、クリックするとパスワードの選択に進みます。これはパスワードリセットのリンクが開くページです (`/login/reset-password?p={token}`。有効期間は [`Auth:PasswordResetExpiryMinutes`](configuration)、既定は 60)。確認ページからのフォームの送信は、`/login?email_confirmed=1` ではなくそのページにリダイレクトされ、メールで送られるリセットリンクと同じように登録時のサインインを引き継ぎます。`returnUrl` がこのサーバーに戻り、プッシュされたリクエストを指定していない場合はその `returnUrl`、それ以外の場合は `continue_client` です。2048 文字を超える `returnUrl` は省かれます。同じ `POST` は、トークンをクエリパラメーターや JSON ボディ (`{ "token": "..." }`) としても受け付けます。JSON の呼び出し元は `{ "message": "Email confirmed successfully.", "appLink": ..., "setPasswordUrl": ... }` を受け取ります。`setPasswordUrl` はそのページの完全なアドレスで、呼び出し元が本人をそこへ案内するためのものです。

`Auth:ClaimAllowedAttributeKeys` が許可するカスタム属性は、登録内容から**取り込まれ**、クリックで適用されます。ページにはこれらも表示されないため、アプリケーションはその値を、アドレスの所有者ではなくフォームに記入した人が入力したものとして扱う必要があります。`Try` ハンドラーがそれを根拠に何かを付与する前に、重要な点を確認してください。

パスワードを選んだ後、ユーザーはそのパスワードでサインインします。確認ボタンをもう一度押しても、2 つ目のリンクは得られません。パスワードを選ぶ前にページが閉じられた場合、アカウントにはまだパスワードがなく、[パスワード忘れ](auth-api#forgot-password)の手続きで同じページへのリンクがメールで送られます。サーバーは、アドレスの引き継ぎが確認されたことを、パスワードが設定されるかアドレスが変わるまでアカウントに記録しています。このメールが送られるのは、`Auth:AllowPasswordlessAccountClaim` がオンで、アカウントが有効で、登録が接続に回されたり拒否されたりせず、そのアドレスでパスワードによるサインインができる (ドメインがどの接続にもルーティングされておらず、パスワードを認めないサインインルールがない) 間だけです。パスワード忘れは、メールを送るかどうかにかかわらず `200` を返します。アドレスによって拒否される場合が 1 つあります。サインインルールがパスワードを認めていない場合、そのドメインのすべてのアドレスには、アカウントの有無にかかわらず `403` が返ります。引き継ぎが一度も確認されていないパスワードのないアカウントには、何も送られません。もう一度登録しても新しいリンクがメールで送られます。アカウントのカスタム属性に記録を入れる余地がなかった場合は、こちらが進む方法です。

### サーバーが行うこと {#what-the-server-does}

1. **登録**: アカウントが存在しパスワードを持たないため、リクエストは引き継ぎとして扱われます。送られたパスワードはハッシュ化されて `PendingPasswordHash` に入ります。これは引き継ぎが待機中であることを示すだけで (どの認証経路もこれを読まず、アカウントのパスワードになることもありません)、許可リストに含まれる `customAttributes` は `PendingClaimJson` に仮置きされます。同時にアカウントのセキュリティスタンプがローテーションされ、すでに受信トレイにある確認リンクはすべて無効になります。それ以外にアカウントが変更されることは**ありません**。アカウントのメールアドレスが元のフローですでに確認済みであっても、確認メールが送信されます。以前の証明は*別の*人物のものであり、引き継ぎには独自の証明が必要だからです。リンクには、そのために仮置きされた内容のダイジェスト `pc=` が含まれます。
2. **確認**: 確認が所有の証明です。サーバーはリンクが*現在*仮置きされている引き継ぎに束縛されていることを確認し、仮置きされた属性を適用し、**`ReprovisionAsync`** (次のセクションを参照) を実行してから、`PendingPasswordHash` を破棄し、再びセキュリティスタンプをローテーションして、本人をパスワードの選択に進ませます。プロビジョニングがアップグレードを拒否した場合、仮置きされた引き継ぎと属性は破棄され、アカウントはパスワードのない、再び引き継ぎ可能な状態のままになるため、中途半端な状態が残ることはありません。[ディレクトリがアドレスを変更](scim#a-change-of-address)し、誰も証明していないアカウントでは、確認はまず以前の第二要素、パスキー、会社のログイン、セッションを削除します。引き継ぐ人は新しい人として扱われます。そのアドレスでパスワードによるサインインができない場合 (ドメインが接続にルーティングされているか、サインインルールがパスワードを認めていない場合)、このようなアカウントは引き継げません。それより前に送信された引き継ぎは、クリックの時点で `address_changed_contact_admin` で拒否されます。

1 回目の引き継ぎが確認される前に 2 回目の引き継ぎが送信されると、仮置きされたものが置き換えられ、最初のリンクは機能しなくなります。そのリンクで確認すると `claim_superseded` が返されます (JSON の `400`、または確認ページからの `/login?error=claim_superseded` へのリダイレクトで、同じ 2 つのパラメーターが付きます)。管理者の「確認メールを送信」の操作によるものなど、`pc=` ダイジェストのないリンクも、引き継ぎが仮置きされている間は同じように失敗します。どちらの場合も、ユーザーは登録し直して新しいリンクを要求します。

ユーザー ID は決して変わらないため、ゲストとしてのプロジェクトへのアクセス、SCIM の紐付け、グループのメンバーシップなど、すべてがアップグレード後も維持されます。

## 3. 下流でアップグレードを行う
{: id="3-do-the-upgrade-downstream"}

引き継ぎの確認は `ReprovisionAsync` を呼び出します。これは通常のプロビジョニングとは異なり、**ユーザーがすでにプロビジョニングされているアプリに対しても**、[TCC の Try/Confirm/Cancel](provisioning) のサイクルを再実行します。それこそが要点です。アプリはこのユーザーをすでに*ゲスト*としてプロビジョニングしているため、通常のプロビジョニングではそのユーザーは省略されます。再プロビジョニングでは、今度は登録のコンテキストを伴った 2 回目の Try が届くため、そのユーザーを格上げできます。

プロビジョニングの `Try` ハンドラーは、その `userId` のレコードをすでに持っているかどうかで「初回のプロビジョニング」と「アップグレード」を区別し、引き継ぎが運んできたコンテキスト (ここでは `org_name`) に応じて処理します。

```javascript
// POST {CallbackUrl}/try
app.post('/provisioning/try', async (req, res) => {
  const { transactionId, userId, email, customAttributes } = req.body;
  const existing = await db.members.findByAuthId(userId);

  if (!existing) {
    // First time we've seen this user: a plain new signup.
    stagePending(transactionId, { userId, email, role: 'member' });
    return res.json({ approved: true });
  }

  if (existing.kind === 'guest') {
    // UPGRADE: the guest is claiming a real account. Create their org from the signup context,
    // and stage the promotion (applied in /confirm). Reject to abort the whole claim if it can't proceed.
    const orgName = customAttributes?.org_name;
    if (!orgName) return res.json({ approved: false, reason: 'Organization name is required' });

    stagePending(transactionId, { userId, upgradeTo: 'standard', orgName });
    // Return org_id so Authagonal stamps it on the user's tokens (org_id claim).
    const orgId = deterministicOrgId(userId);
    return res.json({ approved: true, organizationId: orgId });
  }

  // Already a full member: nothing to do, but approve so the claim completes.
  res.json({ approved: true });
});

// POST {CallbackUrl}/confirm: all apps approved; commit the promotion.
app.post('/provisioning/confirm', async (req, res) => {
  const p = takePending(req.body.transactionId);
  if (p?.upgradeTo === 'standard') {
    await db.orgs.create({ id: deterministicOrgId(p.userId), name: p.orgName, ownerAuthId: p.userId });
    await db.members.promote(p.userId, { kind: 'standard' });
  }
  res.sendStatus(200);
});

// POST {CallbackUrl}/cancel: the claim failed elsewhere; drop the staged promotion.
app.post('/provisioning/cancel', (req, res) => { takePending(req.body.transactionId); res.sendStatus(200); });
```

いずれかのアプリからの `approved: false` (またはコールバックの失敗) があると、確認は `400 provisioning_rejected` で失敗し (API の呼び出し元には JSON ボディ、確認ページからは `/login?error=provisioning_rejected&error_description=...` へのリダイレクト)、アカウントはアップグレードされず、パスワードのない、引き継ぎ可能な状態のままになります。引き継ぎではない登録をプロビジョニングのアプリが拒否した場合は `422` になります。[TCC プロビジョニング](provisioning)を参照してください。承認したレスポンスに含まれる `organizationId` (または追加の `customAttributes`) は、ユーザーにマージされ、そのトークンに載ります。

## 4. アップグレードのコンテキストを安全に渡す
{: id="4-pass-upgrade-context-safely"}

登録の呼び出しに含まれる `customAttributes` は、引き継ぎが登録のコンテキスト (組織名、プラン、紹介元) をプロビジョナーに運ぶための手段です。これらは**仮置き**され、確認リンクのクリック時にのみ適用され、`ClaimAllowedAttributeKeys` で絞り込まれます。この許可リストは厳しく保ってください。フェデレーションユーザーのメールアドレスを*知っている*だけの人物が、本来の所有者のトークンに載る属性を注入するのを防ぐ境界がこれだからです。空の許可リストは予約されていないすべてのキーを許可し (信頼できるファーストパーティのフローには便利です)、値を設定した許可リストは列挙されていないものをすべて破棄します。

許可リストの内容にかかわらず、絞り込みでは常に次の制限が適用され、それに反するものは警告なしに破棄されます (登録自体は成功します)。

- 属性は最大 32 個で、キーは最大 64 文字、値は最大 1024 文字です。
- それらすべてを合わせて、保存される JSON で最大 12,000 文字です。非 ASCII の文字と、`<` や `&` などの記号は 6 文字分になります。超過することになる属性は破棄され、後続のうち収まるものは保持されます。
- 次の予約されたキーは、`ClaimAllowedAttributeKeys` に列挙されていても決して受け付けられません: `federated_connection`、`org_id`、`roles`、`groups`、`sub`、`iss`、`aud`、`scope`、`client_id`、`sid`、`acr`、`amr`、`email`、`email_verified`。

同じ絞り込みは、通常の (引き継ぎではない) セルフサービス登録でも実行されます。

## セキュリティ上の特性 {#security-properties}

- **メールアドレスを知っているだけでは不十分です。** 引き継ぎが完了するのは、アカウント自身の受信トレイが確認リンクを受け取り、それを確認した場合だけです。アドレスを知っているだけの攻撃者がそのメールを受け取ることはありません。
- **仮置きされる引き継ぎは一度に 1 つだけです。** リンクはそのために仮置きされた引き継ぎに束縛されているため、後の引き継ぎを以前のリンクで適用することはできません (`claim_superseded`)。
- **本物の資格情報が上書きされることは決してありません。** 引き継げるのは `PasswordHash` のないアカウントだけです。資格情報を持つアカウントに対する引き継ぎには、通常の列挙に中立な重複のレスポンスが返されます。
- **登録した人がパスワードを設定するのではありません。** 登録時に入力されたパスワードでサインインすることはできません。メールを受け取った人が自分のパスワードを選びます。
- **確認されるまで何も有効になりません。** 仮置きされた属性は、確認されるまで適用されません。アップグレードが拒否されると、すべてが元に戻ります。
- **属性の注入は `ClaimAllowedAttributeKeys` によって制限されます。**

## 関連項目 {#related}

- [TCC プロビジョニング](provisioning): ハンドラーが実装する Try/Confirm/Cancel の契約です。
- [セルフサービス SSO](self-service-sso): そもそもパスワードのないアカウントを作成する JIT のフローです。
