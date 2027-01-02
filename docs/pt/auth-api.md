---
layout: default
title: API de autenticação
locale: pt
---

# API de autenticação

Estes endpoints suportam a SPA de início de sessão. Utilizam autenticação por cookie (`SameSite=Lax`, `HttpOnly`).

Se estiver a construir uma interface de início de sessão personalizada, são estes os endpoints com que tem de a implementar.

## Endpoints {#endpoints}

### Início de sessão {#login}

```
POST /api/auth/login
Content-Type: application/json

{
  "email": "user@example.com",
  "password": "password123"
}
```

**Sucesso (200):** define um cookie de autenticação e devolve:

```json
{
  "userId": "abc123",
  "email": "user@example.com",
  "name": "Jane Doe",
  "mfaAvailable": false
}
```

`mfaAvailable` é `true` quando a `MfaPolicy` do cliente é `Enabled` mas o utilizador ainda não se inscreveu (a interface pode oferecer a configuração); nesse caso, é também incluído um campo `clientId`.

**MFA necessária (200):** se o utilizador tiver MFA inscrita, é-lhe **sempre** apresentado um desafio, independentemente da `MfaPolicy` do cliente que faz o pedido (a MFA é uma propriedade do utilizador/da sessão, não do cliente):

```json
{
  "mfaRequired": true,
  "challengeId": "a1b2c3...",
  "methods": ["totp", "webauthn", "recoverycode"],
  "webAuthn": { /* PublicKeyCredentialRequestOptions */ }
}
```

O cliente deve redirecionar para uma página de desafio de MFA e chamar `POST /api/auth/mfa/verify`.

**Configuração de MFA necessária (200):** se a `MfaPolicy` for `Required` e o utilizador não tiver MFA inscrita, ou, sob qualquer política, se a conta tiver a MFA ativada e nenhum fator confirmado:

```json
{
  "mfaSetupRequired": true,
  "setupToken": "abc123..."
}
```

O cliente deve redirecionar para uma página de configuração de MFA. O token de configuração autentica o utilizador perante os endpoints de configuração de MFA através do cabeçalho `X-MFA-Setup-Token`. Um token de configuração deixa de alterar os métodos de início de sessão assim que a conta tem um fator: as chamadas de configuração e de confirmação respondem então `403 mfa_required`.

**Respostas de erro:**

| `error` | Estado | Descrição |
|---|---|---|
| `invalid_credentials` | 401 | Email ou palavra-passe errados. Deliberadamente idêntico para emails desconhecidos (proteção contra enumeração). |
| `locked_out` | 423 | Demasiadas tentativas falhadas. É incluído `retryAfter` (em segundos). |
| `account_disabled` | 403 | A conta está desativada (só é revelado depois de uma palavra-passe correta) |
| `address_changed` | 403 | Um diretório [mudou o endereço da conta](scim#a-change-of-address) e ninguém comprovou o novo (só é revelado depois de uma palavra-passe correta). `message` diz para repor a palavra-passe |
| `email_not_confirmed` | 403 | O email ainda não foi verificado (só é revelado depois de uma palavra-passe correta) |
| `password_change_required` | 403 | A palavra-passe estava correta, mas o utilizador tem de a alterar antes de obter uma sessão (só é revelado depois de uma palavra-passe correta e de qualquer passo de MFA). O corpo inclui `resetToken`, um token de reposição de utilização única. Ver abaixo. |
| `sso_required` | 409 | O domínio exige SSO. `redirectUrl` aponta para o início de sessão SSO. |
| `sign_in_method_not_allowed` | 403 | A organização do usuário não permite login com senha para este e-mail. A resposta inclui também `allowedMethods` (veja [Recusas por regras de login](#sign-in-rule-refusals)). É verificado antes da senha, então também é devolvido para uma senha errada. |
| `captcha_failed` | 400 | A verificação do Turnstile falhou (só quando o Turnstile está configurado; os pedidos precisam então de um campo `turnstileToken`) |
| `email_required` | 400 | O campo de email está vazio |
| `password_required` | 400 | O campo de palavra-passe está vazio |

**Alteração de palavra-passe obrigatória (403):** um início de sessão com palavra-passe não emite nenhuma sessão a um utilizador assinalado para alterar a palavra-passe (um utilizador migrado de uma origem Duende cujo indicador `ChangePassword` estava ativo; consulte [Migração](migration)). Depois de a palavra-passe e qualquer passo de MFA que o utilizador tenha ou tenha de registar serem superados, a resposta é:

```json
{
  "error": "password_change_required",
  "resetToken": "base64url-token"
}
```

`resetToken` é gerado da mesma forma que o token do email de palavra-passe esquecida: é resgatado em `POST /api/auth/reset-password` como `token`. A interface de início de sessão predefinida envia o utilizador para `/reset-password?p={resetToken}&reason=password_change_required`, onde a página de reposição explica porque é que ele ali está. Uma reposição bem-sucedida define a nova palavra-passe e limpa a exigência; o início de sessão seguinte é um normal. A mesma resposta vem de `POST /api/auth/mfa/verify` (ver abaixo) e das confirmações de configuração de TOTP e WebAuthn quando concluem um início de sessão com palavra-passe. Os inícios de sessão com SAML, OIDC e passkey não são controlados.

### Registo {#register}

```
POST /api/auth/register
Content-Type: application/json

{
  "email": "user@example.com",
  "password": "SecurePass1!",
  "firstName": "Jane",
  "lastName": "Doe"
}
```

Cria uma nova conta de utilizador e envia um email de verificação. Devolve `201 { "success": true, "userId": "..." }`. Campos opcionais: `locale` (etiqueta BCP-47 persistida no utilizador) e `customAttributes` (um mapa de cadeias).

O registo é deliberadamente **neutro face à enumeração**: se o email já estiver registado, a resposta é o mesmo `201` neutro (com um `userId` descartável) e, em vez disso, o verdadeiro titular recebe por email um aviso de início de sessão/reposição. O registo tem também limite de taxa por IP, com `429 rate_limited` quando é excedido (janela e limite configuráveis através de `Auth:MaxRegistrationsPerIp` / `Auth:RegistrationWindowMinutes`).

Um endereço de e-mail sob a [regra de login](organizations#sign-in-rules) de uma organização ou nos `registrationDomains` de uma conexão é respondido antes de criar qualquer coisa: `409 sso_required` com uma `redirectUrl` que leva o endereço como `loginHint` quando a regra exclui a senha e permite exatamente um método externo, ou quando nenhuma regra alcança o endereço e uma conexão é dona do domínio dele, e o `403` de [Recusas por regras de login](#sign-in-rule-refusals) quando a regra exclui a senha e permite nenhum ou vários. Depende só do domínio do endereço, então não revela nada sobre se a conta existe.

### Confirmar email {#confirm-email}

```
GET  /api/auth/confirm-email?token={token}
POST /api/auth/confirm-email?token={token}
```

Confirma o endereço de email do utilizador com o token do email de verificação. `GET` é a hiperligação clicável do email: apresenta uma página de um só clique e não altera nada. O botão da página envia o token por `POST`, e o navegador é redirecionado para `/login?email_confirmed=1`. Um programa que chame `POST` recebe JSON (o token também pode ser enviado num corpo JSON como `{ "token": "..." }`); a resposta inclui um `appLink` opcional (destino "continuar para a aplicação"). Uma confirmação que conclui a [reivindicação de uma conta sem palavra-passe](user-upgrade) leva, em vez disso, à escolha de uma palavra-passe: o navegador é redirecionado para `/login/reset-password?p={token}`, e a resposta JSON traz o endereço completo dessa página em `setPasswordUrl` (`null` nos outros casos). Numa conta já confirmada, premir o botão não esgota a hiperligação, a menos que essa ação conclua a reivindicação de uma conta sem palavra-passe: até a hiperligação expirar, o endereço da conta mudar ou outra coisa alterar o carimbo de segurança da conta (uma reposição de palavra-passe, por exemplo), premi-lo de novo aceita o convite que estiver aberto nesse momento.

Quando o registo veio de um início de sessão, todos os endereços `/login` para onde o navegador é levado mantêm-no: `continue_client` indica o cliente e `returnUrl` contém o pedido ao qual regressar, cada um quando o registo o tinha. Um `returnUrl` com mais de 2048 caracteres é omitido. Isso abrange o redirecionamento de sucesso, os redirecionamentos com `error=` e a hiperligação de início de sessão nas respostas de expirado e de já confirmado da página de um só clique.

### Fornecedores {#providers}

```
GET /api/auth/providers
```

Devolve a lista de fornecedores de identidade externos configurados (para apresentar os botões de SSO):

```json
{
  "providers": [
    { "connectionId": "google", "name": "Google", "type": "oidc", "iconUrl": null, "loginUrl": "/oidc/google/login" }
  ],
  "turnstileSiteKey": null
}
```

As ligações com `AllowedDomains` configurado são **excluídas**: essas são alcançadas a partir do email, através de `/api/auth/sso-check`, em vez de um botão. `turnstileSiteKey` é definido quando o Cloudflare Turnstile está configurado (a interface de início de sessão tem então de enviar um `turnstileToken` nos pedidos de início de sessão, registo e palavra-passe).

### Terminar sessão {#logout}

```
POST /api/auth/logout
```

Termina a sessão de quem chama da mesma forma que `/connect/endsession`: são enviados tokens de back-channel logout às relying parties que tenham um URI registado, as concessões emitidas para essa sessão são revogadas e o cookie de autenticação é limpo. Exige autenticação por cookie e um pedido da mesma origem. Devolve `200`:

```json
{
  "success": true,
  "frontchannel_logout_uris": ["https://myapp.example.com/oidc/frontchannel"]
}
```

`frontchannel_logout_uris` lista os URLs de front-channel logout que quem chama deve carregar (iframes ocultos) para concluir o fim da sessão no browser; está vazio quando nenhum cliente registou nenhum. Consulte [Front-Channel Logout](front-channel-logout).

Com sessões do lado do servidor, se não for possível ler a sessão (uma falha do armazenamento ou da cifra em repouso), nada é terminado: a resposta é `503 temporarily_unavailable` com `Retry-After: 30`, e o cookie é mantido. `/connect/endsession` e os endpoints de logout SAML respondem da mesma forma.

### Palavra-passe esquecida {#forgot-password}

```
POST /api/auth/forgot-password
Content-Type: application/json

{
  "email": "user@example.com"
}
```

Devolve `200` quer a conta exista quer não (proteção contra enumeração), a menos que o pedido seja recusado: demasiados pedidos do mesmo endereço (`429`), uma verificação antibot falhada onde esteja configurada uma (`400`), ou a regra de login abaixo (`403`). Nenhum destes casos depende da conta. Se o utilizador existir e tiver palavra-passe, ou se um diretório [mudou o endereço da conta](scim#a-change-of-address) e ninguém o comprovou, ou se a [reivindicação de uma conta sem palavra-passe](user-upgrade) foi confirmada e nenhuma palavra-passe foi escolhida, envia um email de reposição. A uma conta assim nada é enviado quando uma reposição de palavra-passe [não é uma via de entrada](scim#how-the-person-gets-back-in).

O parâmetro de consulta opcional `returnUrl` (`POST /api/auth/forgot-password?returnUrl=...`) é o início de sessão que a pessoa está a deixar. A interface de início de sessão predefinida envia-o. A ligação de reposição leva-o consigo:

| O `returnUrl` enviado | A ligação de reposição acrescenta |
|---|---|
| Um caminho neste servidor, ou um URL absoluto da origem do emissor, com 2048 caracteres no máximo, sem `request_uri` (um pedido enviado por PAR expira em minutos) | `&returnUrl=...` |
| Qualquer outro que indique um `client_id` | `&continue_client=...` |
| Qualquer outra coisa, ou nada | Nada |

Se a [regra de login](organizations#sign-in-rules) da organização do endereço exclui a senha, a solicitação é recusada com o `403` de [Recusas por regras de login](#sign-in-rule-refusals), e nenhum e-mail é enviado. A recusa é sobre o domínio, então continua sem revelar nada sobre se a conta existe.

### Repor palavra-passe {#reset-password}

```
POST /api/auth/reset-password
Content-Type: application/json

{
  "token": "base64-encoded-token",
  "newPassword": "NewSecurePass1!"
}
```

| `error` | Descrição |
|---|---|
| `weak_password` | Não cumpre os requisitos de robustez |
| `invalid_token` | O token está malformado. Ou o token já não é válido. Isso inclui uma conta desativada e uma conta cuja palavra-passe, endereço ou segundos fatores outra pessoa alterou enquanto a reposição decorria: essa alteração mantém-se e é preciso uma nova ligação. Uma ligação seguida para uma conta que já está desativada não é consumida: funciona se a conta for reativada dentro do prazo de validade da ligação. |
| `token_expired` | O token expirou (validade predefinida de 60 minutos, configurável através de `Auth:PasswordResetExpiryMinutes`) |
| `concurrent_update` | A conta continuou a mudar enquanto a palavra-passe era escrita (`409`). Nada foi alterado e a ligação continua a poder ser usada. |
| `sign_in_method_not_allowed` | A organização do usuário armazenado não permite senha (`403`, com `allowedMethods`). É verificado no resgate do token, então também cobre um link enviado antes da regra, e o token não é gasto. |
| `address_changed_contact_admin` | O domínio do endereço está [encaminhado para uma ligação](scim#how-the-person-gets-back-in), e a conta, cujo [endereço um diretório mudou](scim#a-change-of-address) e que ninguém comprovou, ainda tem um início de sessão da empresa, uma passkey ou um segundo fator (`403`). Nada é removido e o token não é gasto. Só é recusada uma conta que ainda tenha um destes três. Por isso, a ligação de um convite que foi enviado de novo antes de o domínio ser encaminhado continua a funcionar, porque voltar a enviar o convite já os tinha removido a todos. |

Em uma conta cujo [endereço um diretório mudou](scim#a-change-of-address) e que ninguém comprovou, só funciona um link enviado ao novo endereço; qualquer outro token é `invalid_token`. Resgatá-lo remove primeiro a senha anterior, os segundos fatores, as passkeys, os logins da empresa e as sessões, e depois define a senha e confirma o endereço.

Uma reposição bem-sucedida também limpa o indicador `password_change_required` do utilizador.

Uma ligação enviada por e-mail, para repor a palavra-passe ou como convite, só é resgatada enquanto a conta mantiver o endereço para o qual foi enviada: depois de o endereço mudar, a resposta é `400 invalid_token`. As ligações enviadas por uma versão anterior não indicam para onde foram e funcionam como antes.

### Sessão {#session}

```
GET /api/auth/session
```

Devolve as informações da sessão atual, se estiver autenticado:

```json
{
  "authenticated": true,
  "userId": "abc123",
  "email": "user@example.com",
  "name": "Jane Doe"
}
```

Devolve `401` se não estiver autenticado.

### Aplicações {#apps}

```
GET /api/auth/apps
```

Devolve as hiperligações das aplicações do inquilino para o iniciador "voltar à aplicação" da página de conta: clientes ativados que tenham um URI inicial (`initiateLoginUri` tem preferência sobre `clientUri`). Cada entrada é `{ clientId, clientName, homeUri, logoUri, isDefault }`; exatamente uma aplicação é marcada como predefinida (o cliente assinalado, ou o único cliente com URI inicial). Exige autenticação por cookie.

### Perfil (self-service) {#profile-self-service}

```
GET   /api/auth/profile
PATCH /api/auth/profile
```

O utilizador autenticado lê/atualiza os seus próprios campos de perfil não sensíveis: `firstName`, `lastName`, `companyName`, `phone`, `locale`. Os campos null ficam inalterados; o email, a palavra-passe, as funções, o estado de ativação e a organização **não** são editáveis aqui. Ambos devolvem o perfil `{ email, emailConfirmed, firstName, lastName, companyName, phone, locale }`. `GET` também devolve `accountExport` e `accountErasure`, que indicam se a página de conta oferece a exportação de dados e a eliminação da conta (ver [`Auth:ShowAccountExport` / `Auth:ShowAccountErasure`](configuration#authentication)). Um `PATCH` que coincide com outra alteração da conta é aplicado de novo sobre ela; se a conta continuar a mudar, a resposta é `409 concurrent_update` e nada é escrito. Um campo enviado com o valor que a conta tinha quando o pedido a leu fica como essa outra alteração o deixou.

### Sessões (self-service) {#sessions-self-service}

```
GET    /api/auth/sessions
DELETE /api/auth/sessions/{sessionId}
POST   /api/auth/sessions/revoke-others
```

Lista e termina as sessões SSO do próprio utilizador autenticado. Exigem sessões do lado do servidor, que são opcionais: chame `AddAuthagonalServerSideSessions(configuration)` depois de `AddAuthagonal` (Azure Table Storage, lendo `Storage:ConnectionString` ou `Storage:TableServiceUri`), ou registe o seu próprio `ITicketStore` e `IUserSessionRegistry`. Sem registo de sessões, `GET` devolve uma lista vazia, `revoke-others` devolve `{ "revoked": 0 }` e `DELETE` devolve `404 not_supported`. As rotas `DELETE` e `POST` exigem um pedido da mesma origem. Quando inicia sessão um browser cujo cookie nomeia uma sessão que não pode ser lida nem descodificada, essa sessão é removida, pelo que uma cópia do cookie antigo deixa de abrir o que quer que seja. O início de sessão não lê a sessão antiga e espera no máximo 2 segundos pela remoção. É bem-sucedido mesmo que a remoção falhe ou demore mais: é registado um aviso, e o cookie antigo abre a sessão antiga assim que puder ser lida, até expirar. Se a sessão antiga era de outro utilizador, a sua entrada permanece na lista desse utilizador até expirar ou ser revogada. Ao remover a sessão antiga, a sua entrada sai da lista, mas as suas concessões ficam: duram até expirarem, e `POST /revoke-others` ou a remoção do consentimento da aplicação termina-as. Um início de sessão sobre uma sessão que pode ser lida também a remove, e uma remoção que falhe faz falhar o início de sessão. Se ao fim de 2 segundos ainda estiver em curso, é deixada a terminar e o início de sessão prossegue: até terminar, o cookie antigo continua a abrir a sessão antiga e, se falhar, fá-lo até a sessão expirar ou ser revogada.

`GET` devolve as sessões, com a atividade mais recente primeiro:

```json
{
  "sessions": [
    {
      "sessionId": "...",
      "current": true,
      "createdAt": "2026-10-01T02:11:40+00:00",
      "lastSeenAt": "2026-10-04T05:30:12+00:00",
      "expiresAt": "2026-10-08T02:11:40+00:00",
      "ip": "203.0.113.7",
      "userAgent": "Mozilla/5.0 ..."
    }
  ]
}
```

`DELETE` termina uma sessão e devolve `{ "revoked": 1 }`, ou `404 session_not_found`. `POST /revoke-others` termina todas as sessões exceto a de quem chama e devolve `{ "revoked": <count> }`. Ambos notificam também as relying parties de cada sessão terminada (back-channel e front-channel logout) e revogam as concessões vinculadas a ela, pelo que os tokens de atualização guardados nesse dispositivo deixam de funcionar. A página de conta da interface de início de sessão mostra esta lista quando está registado um registo de sessões.

`POST /revoke-others` termina também os dispositivos aprovados a partir deste browser através do [fluxo de dispositivo](#device-authorization-rfc-8628). Um dispositivo desses tem o `sid` deste browser, e as suas concessões de atualização registam, ao longo das rotações, que vieram do fluxo de dispositivo; são revogadas, juntamente com os tokens de acesso emitidos ao abrigo delas. Uma concessão de atualização da sessão atual que não regista como foi emitida, escrita por uma versão anterior, também é terminada, porque pode ser de um dispositivo: uma relying party com sessão iniciada a partir deste browser antes da atualização inicia sessão de novo. Não é enviado nenhum back-channel logout para a sessão atual, e um dispositivo aprovado que ainda não recebeu os seus tokens continua a recebê-los.

As concessões (grants) são associadas pelo `sid` que trazem. As concessões de uma sessão cujo `sid` não pode ser conhecido (uma entrada escrita por uma versão anterior cujo ticket este nó não consegue ler, ou um início de sessão sem claim `sid`) são mantidas. Um registo próprio cujo `SessionId` não seja esse `sid` define `SessionDescriptor.GrantSessionId`. A biblioteca não tem nenhuma rota de administração que termine uma única sessão: um host que a termine através de `IUserSessionRegistry.RevokeAsync` remove as respetivas concessões com `GrantRevocation.RevokeSessionGrantsAsync` e esse valor.

### Verificação de SSO {#sso-check}

```
GET /api/auth/sso-check?email=user@acme.com
```

Verifica se o domínio do email exige SSO:

```json
{
  "ssoRequired": true,
  "providerType": "saml",
  "connectionId": "acme-azure",
  "redirectUrl": "/saml/acme-azure/login"
}
```

Se o SSO não for exigido:

```json
{
  "ssoRequired": false
}
```

### Métodos de login {#sign-in-methods}

```
GET /api/auth/sign-in-methods?email=user@acme.com
```

Anônima como a verificação de SSO e lida apenas a partir do domínio do e-mail, então nunca diz se existe uma conta. Responde quais métodos a [regra de login](organizations#sign-in-rules) de uma organização permite a esse endereço, para que o aplicativo de login mostre só esses, com um aviso de que a organização limita como seus membros entram:

```json
{
  "restricted": true,
  "methods": [
    { "id": "acme-entra", "type": "oidc", "name": "Acme Entra" },
    { "id": "passkey", "type": "passkey", "name": "Passkey" }
  ]
}
```

`type` é `password`, `passkey`, `oidc` ou `saml`; `id` é `password`, `passkey` ou o id da conexão, e `name` o nome de exibição da conexão. Nada mais da regra é devolvido: nem ids de locatário, nem pins, nem a organização. Um endereço sem regra, um malformado e um ausente respondem `{ "restricted": false, "methods": [] }`, e o aplicativo de login mostra todos os métodos como antes. A consulta é uma dica para uma interface de login. A aplicação da regra não depende dela, porque cada porta de entrada consulta a regra por conta própria.

### Recusas por regras de login {#sign-in-rule-refusals}

Quando a [regra de login](organizations#sign-in-rules) de uma organização recusa um login, o login com senha, a conclusão do login sem senha, o registro, o esqueci a senha e a redefinição de senha respondem `403`:

```json
{
  "error": "sign_in_method_not_allowed",
  "error_description": "Your organization requires you to sign in with Acme Entra, a passkey or your email and password.",
  "allowedMethods": [
    { "id": "acme-entra", "type": "oidc", "name": "Acme Entra" },
    { "id": "passkey", "type": "passkey", "name": "Passkey" },
    { "id": "password", "type": "password", "name": "Email and password" }
  ]
}
```

| `error` | Significado |
|---|---|
| `sign_in_method_not_allowed` | O método não está entre os que a regra permite. `error_description` nomeia os permitidos. |
| `sign_in_account_not_managed` | A conexão é permitida, mas seu token não vem do locatário Entra fixado (`tid`) nem do domínio hospedado (`hd`) da organização, ou não traz essa declaração. `error_description` nomeia a conta a usar no lugar. |

`allowedMethods` lista o que a regra permite, na forma da consulta acima: primeiro as conexões, depois a passkey, depois a senha. `error_description` está em inglês; uma interface de login deve mostrar a própria tradução de `error`.

O callback OIDC e o ACS do SAML recusam por redirecionamento, antes de criar qualquer usuário, para o endereço de retorno do próprio login. No fluxo normal esse endereço é `/connect/authorize`, que envia ao aplicativo de login `?error=<code>` sem a descrição, portanto uma interface de login própria deve mostrar a sua própria frase para o código. Um login iniciado com `idp_hint`, ou encaminhado para a conexão de uma organização antes de alguém ter feito login, devolve o erro à aplicação, no `redirect_uri` dela.

Um login da empresa que uma conta já tem, e que não comprova o seu [endereço alterado](scim#a-change-of-address), volta do mesmo modo, com `error=address_changed`: ao aplicativo de login como `?error=address_changed`, ou à aplicação no `redirect_uri` dela, com um `error_description`. Quando uma redefinição de senha [não é uma via de entrada](scim#how-the-person-gets-back-in), o código é `address_changed_contact_admin` nos dois lugares.

Uma sessão existente é verificada de novo contra a regra. Em `/connect/authorize`, uma sessão cujo método já não é permitido é desconectada e enviada para o login (`login_required` com `prompt=none`), e um refresh é recusado com `invalid_grant` mantendo a concessão, então a sessão volta quando a regra voltar a permitir o método da sessão. Um token emitido por `POST /api/v1/token` é isento. Veja [Uma sessão é verificada de novo](organizations#a-session-is-checked-again).

### Política de palavras-passe {#password-policy}

```
GET /api/auth/password-policy
```

Devolve os requisitos de palavra-passe do servidor (configurados através de `PasswordPolicy` nas definições):

```json
{
  "rules": [
    { "rule": "minLength", "value": 8, "label": "At least 8 characters" },
    { "rule": "uppercase", "value": null, "label": "Uppercase letter" },
    { "rule": "lowercase", "value": null, "label": "Lowercase letter" },
    { "rule": "digit", "value": null, "label": "Number" },
    { "rule": "specialChar", "value": null, "label": "Special character" }
  ]
}
```

A interface de início de sessão predefinida obtém este endpoint na página de reposição da palavra-passe para apresentar os requisitos de forma dinâmica.

## Requisitos de palavra-passe predefinidos {#default-password-requirements}

Com a configuração predefinida, as palavras-passe têm de cumprir todos estes requisitos:

- Pelo menos 8 caracteres
- Pelo menos uma letra maiúscula
- Pelo menos uma letra minúscula
- Pelo menos um algarismo
- Pelo menos um carácter não alfanumérico
- Pelo menos 2 caracteres distintos

Podem ser personalizados através da secção de configuração `PasswordPolicy`; consulte [Configuração](configuration).

## Endpoints de MFA {#mfa-endpoints}

### Verificação de MFA {#mfa-verify}

```
POST /api/auth/mfa/verify
Content-Type: application/json

{
  "challengeId": "a1b2c3...",
  "method": "totp",
  "code": "123456"
}
```

Verifica um desafio de MFA. Em caso de sucesso, define o cookie de autenticação e devolve as informações do utilizador. Se o desafio provier de um início de sessão com palavra-passe de um utilizador assinalado para alterar a palavra-passe, um código correto é respondido com `403 password_change_required` e um `resetToken` em vez disso (o desafio é consumido e não é definido nenhum cookie; ver [Início de sessão](#login)). Uma conta desativada depois do primeiro passo do início de sessão recebe `403 account_disabled`, antes de qualquer código ser verificado ou gasto.

**Métodos:**

| `method` | Campos obrigatórios | Descrição |
|---|---|---|
| `totp` | `code` (6 algarismos) | Palavra-passe de utilização única baseada no tempo, gerada pela aplicação de autenticação |
| `webauthn` | `assertion` (cadeia JSON) | Resposta de asserção WebAuthn de `navigator.credentials.get()` |
| `recovery` | `code` (`XXXX-XXXX`) | Código de recuperação de utilização única (consumido quando é utilizado) |

**Semântica das novas tentativas:** um código errado **não** consome o desafio; o código é validado primeiro e o desafio só é consumido em caso de sucesso, pelo que o utilizador pode tentar novamente com o mesmo `challengeId` depois de se enganar num algarismo (`401 invalid_code` / `assertion_failed`). Cada desafio tolera **5 tentativas falhadas**; a 5.ª falha consome-o e devolve `401 too_many_attempts`, obrigando a um novo início de sessão (o que limita a força bruta sobre o TOTP a 5 tentativas por desafio). Os desafios também expiram (predefinição de 5 minutos, `Auth:MfaChallengeExpiryMinutes`); um `challengeId` expirado, desconhecido ou já consumido devolve `invalid_challenge`. Os códigos TOTP estão ainda protegidos contra reutilização: um código de um intervalo de tempo já utilizado é rejeitado.

Os fatores errados contam para o mesmo bloqueio de conta que as palavras-passe erradas (`Auth:MaxFailedAttempts`), e uma conta bloqueada é recusada aqui com `423 locked_out`. Numa conta com segundo fator, o passo da palavra-passe deixa a contagem como está; esta é limpa quando o início de sessão é concluído.

### Alterar fatores {#changing-factors}

Com um segundo fator ativo na conta, `totp/setup`, `totp/confirm`, `webauthn/setup`, `webauthn/confirm`, `recovery/generate` e `DELETE credentials/{credentialId}` precisam de uma sessão que tenha concluído a autenticação multifator e, caso contrário, devolvem `403`:

```json
{ "error": "mfa_required", "message": "Sign in again with your second factor to change your sign-in methods." }
```

O primeiro fator pode ser inscrito a partir de uma sessão iniciada apenas com palavra-passe. O carimbo de segurança é renovado antes de o fator ficar ativo, pelo que as outras sessões terminam, e a atual é emitida de novo. Estes endpoints respondem `401` a uma sessão emitida com um carimbo anterior. Um token de configuração emitido com um carimbo anterior recebe `401` enquanto a conta não tiver nenhum segundo fator ativo, e `403` `mfa_required` assim que tiver um. `/api/auth/mfa/verify` responde `invalid_challenge` a um desafio emitido com um carimbo anterior. Uma ligação de verificação de email enviada antes da inscrição também deixa de funcionar. Um utilizador com palavra-passe confirma o endereço através de uma reposição de palavra-passe; para uma conta sem palavra-passe, um administrador envia um novo email de verificação (`POST /api/v1/profile/{userId}/send-verification-email`, consulte a [API de administração](admin-api#send-verification-email)).

### Estado da MFA {#mfa-status}

```
GET /api/auth/mfa/status
```

Devolve os métodos de MFA em que o utilizador está inscrito. Exige autenticação por cookie ou o cabeçalho `X-MFA-Setup-Token`.

```json
{
  "enabled": true,
  "offered": true,
  "methods": [
    { "id": "cred-id", "type": "totp", "name": "Authenticator app", "createdAt": "...", "lastUsedAt": "..." }
  ]
}
```

`offered` é `false` quando a `MfaPolicy` de todos os clientes é `Disabled`, ou seja, o inquilino tem a MFA desativada, para que a interface de configuração se possa ocultar. As entradas de códigos de recuperação contêm ainda `isConsumed`.

### Configuração de TOTP {#totp-setup}

```
POST /api/auth/mfa/totp/setup
→ { "setupToken": "...", "qrCodeDataUri": "data:image/png;base64,...", "manualKey": "BASE32..." }

POST /api/auth/mfa/totp/confirm
{ "setupToken": "...", "code": "123456" }
→ { "success": true }
```

Quando a confirmação é o último passo de um início de sessão com palavra-passe de um utilizador assinalado para alterar a palavra-passe (foi feita com um token de configuração), o registo mantém-se, o token de configuração é consumido e a resposta é `403 password_change_required` com um `resetToken` (ver [Início de sessão](#login)). A confirmação de WebAuthn que se segue faz o mesmo.

Com um token de configuração, confirmar conclui um início de sessão, por isso uma conta bloqueada é recusada com `423 locked_out`, tal como `/api/auth/mfa/verify` a recusa. Isto aplica-se também à confirmação de WebAuthn que se segue.

Confirmar um primeiro fator ativa também a autenticação multifator na conta. Quando isso não pode ser escrito porque a conta continua a mudar, o fator é novamente removido e a resposta é `409 concurrent_update`: nada foi inscrito. Comece de novo a configuração a partir da mesma sessão, ou com o mesmo token de configuração, que expira quando teria expirado; se entretanto outra pessoa tiver terminado as sessões da conta, inicie sessão de novo. Isto aplica-se também à confirmação WebAuthn abaixo.

### Configuração de WebAuthn / chave de acesso {#webauthn--passkey-setup}

```
POST /api/auth/mfa/webauthn/setup
→ { "setupToken": "...", "options": { /* PublicKeyCredentialCreationOptions */ } }

POST /api/auth/mfa/webauthn/confirm
{ "setupToken": "...", "attestationResponse": "..." }
→ { "success": true, "credentialId": "..." }
```

A inscrição de uma chave de acesso exige **primeiro uma credencial TOTP confirmada** (`400 totp_required_first`): as chaves de acesso são uma comodidade por dispositivo, assente num fator de base portátil, pelo que uma conta nunca pode ficar apenas com chaves de acesso e presa a um dispositivo. Os utilizadores cujo domínio de email é encaminhado para SSO não podem inscrever uma chave de acesso local (`400 sso_managed`), porque contornaria o IdP do inquilino. Um ID de credencial já registado em **qualquer** conta, incluindo a do próprio utilizador que se está a inscrever, é rejeitado com `409 credential_already_registered`, porque um duplicado reiniciaria o contador de assinaturas dessa credencial e faria duas linhas partilhar uma única entrada de pesquisa.

### Códigos de recuperação {#recovery-codes}

```
POST /api/auth/mfa/recovery/generate
→ { "codes": ["ABCD-1234", "EFGH-5678", ...] }
```

Gera 10 códigos de recuperação de utilização única. Exige que esteja inscrito pelo menos um método principal (TOTP ou WebAuthn). Gerar de novo substitui todos os códigos de recuperação existentes.

### Remover credencial de MFA {#remove-mfa-credential}

```
DELETE /api/auth/mfa/credentials/{credentialId}
→ { "success": true }
```

Remove uma credencial de MFA específica. Se o último método principal for removido, a MFA é desativada para o utilizador. Exige uma sessão real por cookie; um token de configuração é rejeitado com `403 session_required` (os tokens de configuração existem apenas para adicionar um primeiro fator, nunca para enfraquecer a MFA).

### Início de sessão com chave de acesso, sem palavra-passe {#passwordless-passkey-login}

```
POST /api/auth/mfa/passwordless/begin
→ { "challengeId": "...", "options": { /* PublicKeyCredentialRequestOptions */ } }

POST /api/auth/mfa/passwordless/complete
{ "challengeId": "...", "assertion": "..." }
→ { "userId": "...", "email": "...", "name": "..." }
```

Início de sessão com credencial detetável (chave de acesso residente) sem contexto de utilizador prévio: `begin` emite um desafio de asserção com uma lista `allowCredentials` vazia, e `complete` resolve o utilizador **a partir da** chave de acesso escolhida, verifica a asserção e inicia a sessão (a sessão contém o marcador de MFA, já que uma chave de acesso é uma autenticação forte resistente a phishing). Como nenhum utilizador foi identificado antes da cerimónia, o passo 6 da WebAuthn §7.2 torna aqui obrigatório o user handle do autenticador: uma asserção sem ele é recusada com `401 user_handle_required`, e uma que indique uma conta diferente da do titular da credencial com `401 credential_not_found`. Se o domínio de email do utilizador resolvido for encaminhado para SSO, o início de sessão é recusado com `409 sso_required` + `redirectUrl`, para que uma chave de acesso local não possa contornar um IdP obrigatório.

Se a [regra de login](organizations#sign-in-rules) da organização do usuário exclui a passkey, `complete` é recusado com o `403` de [Recusas por regras de login](#sign-in-rule-refusals), depois da verificação `sso_required`. Um login com passkey conta como `passkey`.

Enquanto uma [mudança de endereço](scim#a-change-of-address) feita por um diretório não está comprovada, uma passkey que passa estas verificações recebe a resposta `403 address_changed`, ou `403 address_changed_contact_admin` quando uma [regra de login](organizations#sign-in-rules) exclui a palavra-passe.

## Autorização de dispositivos (RFC 8628) {#device-authorization-rfc-8628}

### Pedir um código de dispositivo {#request-device-code}

```
POST /connect/deviceauthorization
Content-Type: application/x-www-form-urlencoded

client_id=my-cli&scope=openid+profile
```

Devolve um código de dispositivo, um código de utilizador e um URI de verificação:

```json
{
  "device_code": "abc123...",
  "user_code": "ABCD-EFGH",
  "verification_uri": "https://auth.example.com/device",
  "verification_uri_complete": "https://auth.example.com/device?user_code=ABCD-EFGH",
  "expires_in": 300,
  "interval": 5
}
```

Quando o cliente indica um [conjunto de personalização](branding#branding-sets), `verification_uri_complete` termina também em `&client_id=...`, para que as páginas de início de sessão possam usar esse conjunto. `GET /device` passa `user_code` e `client_id` à página `/device` da aplicação de início de sessão. `verification_uri` nunca leva um cliente.

`expires_in` provém do `DeviceCodeLifetimeSeconds` do cliente (predefinição 300). O dispositivo apresenta ao utilizador o `verification_uri` e o `user_code` e depois consulta periodicamente o endpoint de token com o `device_code`, com um intervalo nunca inferior a `interval` segundos, caso contrário o endpoint de token responde `slow_down` (RFC 8628 §3.5). Enquanto o utilizador ainda não tiver aprovado, o endpoint de token devolve `authorization_pending`. O utilizador visita o URI de verificação, inicia sessão e introduz o código de utilizador para aprovar.

### Mostrar o pedido antes de aprovar {#show-the-request-before-approving}

```
GET /api/auth/device/info?user_code=ABCD-EFGH
```

Exige autenticação por cookie. Descreve o que o código concederia, para que o ecrã de aprovação possa mostrar ao utilizador que aplicação está a pedir antes de este aprovar (um fluxo de dispositivo iniciado por um atacante e aprovado num pedido opaco é o padrão de consentimento ilícito contra o qual a RFC 8628 §5.4 alerta):

```json
{
  "clientId": "my-cli",
  "clientName": "My CLI",
  "clientUri": "https://example.com",
  "logoUri": null,
  "scopes": ["openid", "profile"]
}
```

`scopes` é o que seria efetivamente concedido, depois da verificação de funções por utilizador nos âmbitos restritos por função, e não o pedido em bruto. Erros: `401 not_authenticated`, `400 user_code_required`, `400 invalid_user_code` (desconhecido, consumido ou expirado), `400 expired`. Partilha o contador de limite de taxa da aprovação (abaixo).

### Aprovar dispositivo {#approve-device}

```
POST /api/auth/device/approve
Content-Type: application/x-www-form-urlencoded

user_code=ABCD-EFGH&scopes=openid+profile
```

Exige autenticação por cookie e um pedido da mesma origem. `scopes` é opcional (separado por espaços): só pode restringir aquilo a que o utilizador tem direito, nunca alargá-lo, e omiti-lo concede tudo aquilo a que tem direito. Aprova o código de dispositivo para o utilizador atual e devolve `200 { "approved": true }`. O dispositivo pode então trocar o código de dispositivo por tokens através do endpoint de token, com o tipo de concessão `urn:ietf:params:oauth:grant-type:device_code`.

O código submetido é normalizado conforme a RFC 8628 §6.1 antes da pesquisa: é convertido em maiúsculas e todos os caracteres fora do alfabeto de 31 caracteres do código são descartados. `ABCD-EFGH`, `abcd-efgh`, `ABCDEFGH`, `ABCD EFGH` e um copiar-colar que transformou o hífen num travessão são todos o mesmo código. O hífen existe apenas para facilitar a leitura do código em voz alta.

| Estado | `error` | Significado |
|---|---|---|
| 400 | `user_code_required`, `invalid_user_code`, `expired` | Como em `info` |
| 401 | `not_authenticated` | O carimbo de segurança da conta mudou desde que esta sessão iniciou, ou o utilizador está desativado ou eliminado. A sessão é terminada |
| 400 | `invalid_scope` | Foi indicado `scopes`, mas nenhum deles é um âmbito a que o utilizador tenha direito |
| 403 | `access_denied` | O utilizador não tem direito a nenhum dos âmbitos pedidos (`Scope.AllowedRoles`) |
| 403 | `mfa_enrolment_required` | A política de MFA efetiva do cliente é `Required` e o utilizador não tem segundo fator; inscreva-se e volte a aprovar |

A introdução tem um limite de dez tentativas por minuto por titular (RFC 8628 §5.1), partilhado entre `info`, `approve` e `deny`; a décima primeira devolve `429`. Esse contador é por nó com o limitador de taxa em processo predefinido, pelo que uma implementação com várias réplicas deve também impor o limite na periferia da rede.

### Recusar dispositivo {#deny-device}

```
POST /api/auth/device/deny
Content-Type: application/x-www-form-urlencoded

user_code=ABCD-EFGH
```

Exige autenticação por cookie e um pedido da mesma origem. Regista a recusa do utilizador e devolve `200 { "success": true }`. A consulta seguinte do dispositivo ao endpoint de token recebe `access_denied` (RFC 8628 §3.5) em vez de `authorization_pending` até o código expirar. Os mesmos erros e o mesmo contador de limite de taxa que `info`.

## Introspeção de tokens (RFC 7662) {#token-introspection-rfc-7662}

```
POST /connect/introspect
Content-Type: application/x-www-form-urlencoded
Authorization: Basic base64(client_id:client_secret)

token=eyJhbGci...
```

Ou com credenciais codificadas como formulário:

```
POST /connect/introspect
Content-Type: application/x-www-form-urlencoded

token=eyJhbGci...&client_id=my-app&client_secret=secret
```

Devolve os metadados do token:

```json
{
  "active": true,
  "sub": "user-id",
  "client_id": "my-app",
  "scope": "openid profile",
  "iss": "https://auth.example.com",
  "exp": 1234567890,
  "iat": 1234567890,
  "token_type": "Bearer"
}
```

Os tokens inativos ou inválidos devolvem `{ "active": false }`. Suporta tanto tokens de acesso JWT como tokens de atualização opacos.

Quando um diretório deu à conta do token outro endereço de email, a resposta é `{ "active": false }` até o novo endereço ser comprovado, e assim continua depois disso para um token anterior à comprovação (ver [Uma mudança de endereço](scim#a-change-of-address)).

Um servidor que não leu nenhuma chave de assinatura não consegue avaliar um JWT e responde `503` `temporarily_unavailable` com `Retry-After: 30`, e não `{ "active": false }`; um token de atualização, que não precisa de chave, continua a ser inspecionado.

Um armazenamento que não possa ser lido enquanto o token é avaliado faz o pedido falhar com `500` `server_error`, para que `{ "active": false }` nunca seja a resposta para um token que ninguém conseguiu verificar. Volte a perguntar.

## Endpoints de consentimento {#consent-endpoints}

### Informações de consentimento {#consent-info}

```
GET /consent/info?client_id=my-app
```

Exige autenticação por cookie. Devolve os detalhes do cliente e os âmbitos pedidos para a página de consentimento. Os âmbitos não são retirados da query string: são a oferta que o endpoint de autorização registou para este utilizador e este cliente (depois da filtragem pelas funções a que tem direito), pelo que uma ligação forjada não consegue colocar o nome de um cliente de confiança por cima de uma lista de permissões escolhida por quem chama.

```json
{
  "clientId": "my-app",
  "clientName": "My Application",
  "description": null,
  "clientUri": null,
  "logoUri": null,
  "scopes": ["openid", "profile", "email"],
  "scopeDetails": [
    { "name": "openid", "displayName": null, "description": null, "emphasize": false, "required": false, "group": null },
    { "name": "profile", "displayName": null, "description": null, "emphasize": false, "required": false, "group": null },
    { "name": "email", "displayName": null, "description": null, "emphasize": false, "required": false, "group": null }
  ]
}
```

`scopeDetails` acompanha `scopes` em paralelo (mesma ordem, uma entrada por âmbito), pelo que uma aplicação de início de sessão que só leia `scopes` continua a funcionar. Cada entrada contém a apresentação registada para esse âmbito:

| Campo | Significado |
|---|---|
| `name` | O nome do âmbito, tal como em `scopes`. |
| `displayName` | O nome de apresentação registado, ou `null` quando o âmbito não está registado. |
| `description` | A descrição registada, ou `null`. |
| `emphasize` | `true` quando o âmbito está registado como tendo consequências, para que o ecrã possa chamar a atenção para ele. A predefinição é `false`. |
| `required` | `true` quando o âmbito está registado como não recusável: o ecrã mostra-o assinalado e bloqueado. A predefinição é `false`. |
| `group` | O título sob o qual o âmbito é arrumado, ou `null` para o mostrar isoladamente. |

Um âmbito não registado produz `null` em `displayName`, `description` e `group` e `false` nos dois indicadores, e a aplicação de início de sessão recorre ao seu próprio texto. Consulte [Âmbitos](scopes) para registar o texto.

Erros:

| Estado | Corpo | Quando |
|---|---|---|
| `401` | nenhum | Nenhum utilizador com sessão iniciada. |
| `404` | `{ "error": "client_not_found" }` | `client_id` desconhecido. |
| `400` | `{ "error": "no_pending_consent_request" }` | Não existe nenhuma oferta de consentimento válida para este utilizador e este cliente (nenhuma foi registada, ou expirou). |

### Submeter consentimento {#submit-consent}

```
POST /consent
Content-Type: application/json

{
  "clientId": "my-app",
  "decision": "allow",
  "scopes": ["openid", "profile", "email"],
  "returnUrl": "/connect/authorize?..."
}
```

Regista a decisão de consentimento do utilizador (exige autenticação por cookie) e devolve `{ "redirect": "..." }` para a SPA navegar até lá. Ao permitir, os âmbitos concedidos são persistidos (filtrados pelos `AllowedScopes` do cliente, para que um corpo adulterado não possa registar âmbitos que o cliente não poderia pedir) e o redirecionamento aponta de volta para o fluxo de autorização. Com `"decision": "deny"`, o redirecionamento aponta para o `redirect_uri` do cliente com um erro `access_denied`. Um pedido enviado por push (`request_uri`) recebe a mesma resposta, no `redirect_uri` e com o `state` que foram enviados. A página pode seguir esta resposta tal como está: o servidor só coloca nela um `redirect_uri` que o cliente tenha registado, ou `/`. Uma página de consentimento própria não deve limitá-la aos URLs iniciais das aplicações, como faz `resolveRedirect`, porque um cliente assim não precisa de ter URL inicial e pode estar em loopback ou num esquema personalizado; recuse apenas os esquemas que executam script (`javascript:`, `data:`, `vbscript:`, `blob:`).

Uma sessão cuja conta mudou de carimbo de segurança, ou cujo utilizador está desativado ou eliminado, não regista nada: é terminada e recebe `401`.

### Listar concessões {#list-grants}

```
GET /consent/grants
```

Devolve todas as aplicações que o utilizador autorizou:

```json
[
  {
    "clientId": "my-app",
    "clientName": "My Application",
    "scopes": ["openid", "profile", "email"],
    "consentedAt": "2026-04-09T12:00:00Z"
  }
]
```

### Revogar concessão {#revoke-grant}

```
DELETE /consent/grants/{clientId}
```

Revoga o consentimento de uma aplicação específica. Será pedido ao utilizador que volte a consentir no seu próximo início de sessão.

## Descoberta e chaves de assinatura (JWKS) {#discovery-and-signing-keys-jwks}

Ambos são públicos e anónimos. São o que um servidor de recursos utiliza para validar os tokens que este servidor emite.

```
GET /.well-known/openid-configuration
GET /.well-known/oauth-authorization-server
GET /.well-known/openid-configuration/jwks
```

- Os dois caminhos de metadados devolvem o mesmo documento de descoberta; o seu `jwks_uri` é `{issuer}/.well-known/openid-configuration/jwks`.
- O JWKS lista todas as chaves de assinatura não expiradas (`kty`, `use`, `kid`, `alg` e `crv`/`x`/`y` para as chaves EC). A rotação publica a chave seguinte com dias de antecedência, pelo que uma cópia em cache nunca deixa de ter a chave com que um token foi assinado.
- As respostas incluem `Cache-Control: public, max-age=3600`.
- A assinatura é apenas ES256; a descoberta anuncia `id_token_signing_alg_values_supported: ["ES256"]`.
- O emissor provém de `ITenantContext` e as chaves de `IKeyManager`, pelo que um anfitrião multi-inquilino com um gestor de chaves por inquilino serve chaves por inquilino.
- Um nó que não leu nenhuma chave de assinatura responde ao pedido do JWKS com `503` `temporarily_unavailable` e `Retry-After: 30`, e não com um conjunto de chaves vazio.

## Comportamento do endpoint de autorização {#authorization-endpoint-behaviour}

`GET /connect/authorize` é o ponto de entrada do fluxo de código de autorização. Há dois comportamentos que importam a quem construa um cliente ou uma interface de início de sessão sobre ele.

### Emissor na resposta (RFC 9207) {#issuer-in-the-response-rfc-9207}

Todos os redirecionamentos de volta para o `redirect_uri` do cliente contêm um parâmetro de query `iss` com o emissor, tanto em caso de sucesso (juntamente com `code` e `state`) como de erro (juntamente com `error`, `error_description` e `state`). O mesmo se aplica ao redirecionamento de erro quando um utilizador recusa o consentimento em `/consent`. O documento de descoberta anuncia-o com `authorization_response_iss_parameter_supported: true`. Um cliente que comunique com vários servidores de autorização deve comparar `iss` com o emissor com que iniciou o fluxo, que é o que neutraliza o ataque de mix-up; os clientes que ignoram o parâmetro não são afetados. Os erros gerados antes de se conhecer um `redirect_uri` de confiança (`client_id` desconhecido, um URI de redirecionamento não registado) são devolvidos como um corpo de erro JSON e não como um redirecionamento, pelo que não têm `iss`.

### `prompt` e `max_age` {#prompt-and-max_age}

| Pedido | Comportamento |
|---|---|
| `prompt=login` | Uma sessão existente é terminada e o utilizador é enviado para `/login` para se autenticar novamente. O valor `login` é retirado do `returnUrl` para que o novo início de sessão não seja obrigado a voltar a autenticar-se num ciclo; `consent` permanece e é pedido depois do início de sessão. Num [pedido enviado previamente](par), o prompt acompanha o payload guardado, e o ciclo é quebrado exigindo que o `auth_time` da sessão seja igual ou posterior ao momento em que o pedido foi enviado (num início de sessão através de um fornecedor de identidade, o momento em que esse início de sessão foi concluído aqui) |
| `prompt=select_account` | Tratado como `prompt=login`: o servidor mantém uma sessão por browser, pelo que a escolha de conta é o ecrã de início de sessão |
| `prompt=create` | Um utilizador não autenticado é enviado para `/login/register` em vez do formulário de início de sessão. Uma sessão existente simplesmente prossegue |
| `prompt=consent` | O ecrã de consentimento é apresentado mesmo que uma concessão guardada satisfaça o pedido, uma vez por pedido (o marcador de satisfeito é de utilização única) |
| `prompt=none` | Nunca é apresentada nenhuma interface. O servidor responde com um redirecionamento que contém `login_required` (sem sessão), `interaction_required` (é necessária elevação ou inscrição de MFA) ou `consent_required` (é necessário consentimento) |
| `max_age=N` | Se o `auth_time` da sessão tiver mais de `N` segundos, estiver ausente, ou [não tiver sido indicado](#a-provider-that-does-not-say-when-it-authenticated-the-user) pelo fornecedor de identidade que iniciou a sessão, o utilizador volta a autenticar-se exatamente como com `prompt=login`. `max_age=0` volta sempre a autenticar. Quando o utilizador é enviado para iniciar sessão, `max_age` é retirado do `returnUrl`, para que o início de sessão seguinte não seja pedido duas vezes |

`prompt=none` combinado com qualquer outro valor é rejeitado com `invalid_request`, tal como qualquer valor fora de `none`, `login`, `consent`, `select_account` e `create`. O anfitrião incorporável `Authagonal.Protocol` respeita `prompt=login`, `select_account`, `none` e `max_age` da mesma forma, mas não tem interface de consentimento, pelo que responde a `prompt=consent` com `consent_required`.

### Inícios de sessão através de um fornecedor de identidade {#sign-ins-through-an-identity-provider}

Quando o authorize envia o utilizador para uma ligação SAML ou OIDC, `prompt=login` e `max_age` acompanham o pedido. Um AuthnRequest SAML leva `ForceAuthn="true"` para qualquer um dos dois. Um pedido de autorização OIDC a montante leva `max_age=N` para um `max_age`, e `prompt=login` para um `prompt=login` ou um `max_age=0`. Um `prompt=login` sem `max_age` próprio envia também `max_age=0`, que o OIDC Core considera equivalente, para que o fornecedor tenha de indicar `auth_time`. Chegam aos endpoints de federação no `returnUrl` como `upstream_reauth` e `upstream_age_limit`, pelo que uma interface de início de sessão personalizada tem de passar o `returnUrl` sem alterações. Num [pedido enviado previamente](par), o servidor verifica também ele próprio a exigência enviada.

O `auth_time` da sessão, e portanto o do ID token, é o momento em que o fornecedor diz ter autenticado o utilizador: o `AuthnInstant` da asserção, ou o `auth_time` do id_token a montante. Um valor posterior a agora é lido como agora. Um valor em falta também, quando o pedido não solicita `prompt=login` nem `max_age`, ou quando a ligação o aceita ([abaixo](#a-provider-that-does-not-say-when-it-authenticated-the-user)). Uma fração ou uma cadeia numérica é arredondada por defeito; um valor que não é um número é recusado com `login_required` quando o pedido levava qualquer um dos dois parâmetros e, caso contrário, é lido como em falta. Concluir um segundo fator aqui não o altera.

Se esse momento for demasiado antigo para o pedido (mais de 5 minutos para `prompt=login`, mais de `max_age` mais 5 minutos para `max_age`, servindo os 5 minutos para cobrir diferenças de relógio), não é criada nenhuma sessão, e o cliente recebe `error=login_required` no seu URI de redirecionamento.

#### Um fornecedor que não diz quando autenticou o utilizador {#a-provider-that-does-not-say-when-it-authenticated-the-user}

Um id_token a montante sem `auth_time`, ou uma asserção sem `AuthnInstant`, não pode responder a `prompt=login` nem a `max_age`: não é criada nenhuma sessão e o cliente recebe `error=login_required`, tanto no callback do fornecedor como na retoma de um pedido enviado (PAR). Uma sessão iniciada por um fornecedor assim também não responde a um `max_age` posterior: o utilizador é enviado para iniciar sessão novamente, e o fornecedor tem então de indicar o momento. Um pedido sem nenhum dos dois parâmetros não é afetado.

- O [Microsoft Entra ID](https://learn.microsoft.com/en-us/entra/identity-platform/optional-claims-reference) envia `auth_time` apenas quando é adicionado ao registo da aplicação como claim opcional. Adicione-o.
- O [Google](https://developers.google.com/identity/openid-connect/reference) envia `auth_time` apenas quando o pedido de autorização o solicita no parâmetro `claims`, que o Authagonal não adiciona, e não documenta `prompt=login` nem `max_age`. Se os clientes que enviam um deles tiverem mesmo assim de poder iniciar sessão através do Google, ative `AllowUnstatedAuthTime` nessa ligação.

`AllowUnstatedAuthTime` é definido por ligação, OIDC ou SAML, e está desativado por predefinição. Quando está ativado, a falta do momento é aceite e `auth_time` é o momento em que o início de sessão foi concluído aqui. Isso não demonstra que o fornecedor autenticou o utilizador de novo, pelo que um cliente que envie `prompt=login` ou `max_age` não obtém essa garantia dessa ligação. Um momento que o fornecedor indique continua a ser verificado. Defina-o na criação da ligação, depois através da [API de administração](admin-api), ou na configuração de inicialização, cujo valor é escrito em cada arranque. Uma sessão criada enquanto estava ativado mantém essa tolerância até terminar.

Sem nenhum dos dois parâmetros, nada é pedido ao fornecedor, e `auth_time` continua a ser o momento que o fornecedor comunica: quando o fornecedor reutilizou a sua própria sessão, pode ter horas ou dias. O servidor não tem uma idade máxima predefinida para um cliente. Um cliente que compare `auth_time` com um limite próprio deve enviar esse limite como `max_age`.

## Construir uma interface de início de sessão personalizada {#building-a-custom-login-ui}

A SPA predefinida (`login-app/`) é uma implementação desta API. Para construir a sua própria:

1. Sirva a sua interface nos caminhos `/login`, `/forgot-password`, `/reset-password`, `/consent`, `/device`
2. O endpoint de autorização redireciona os utilizadores não autenticados para `/login?returnUrl={encoded-authorize-url}`
3. Depois de um início de sessão bem-sucedido (cookie definido), redirecione o utilizador para o `returnUrl`
4. As ligações de reposição da palavra-passe utilizam `{Issuer}/login/reset-password?p={token}` (a SPA de início de sessão está montada em `/login`), seguido de `&returnUrl=...` ou `&continue_client=...` quando o pedido veio com um início de sessão (ver [Palavra-passe esquecida](#forgot-password)). Mantenha-o nas suas ligações para voltar ao início de sessão e para pedir de novo
5. Mantenha `returnUrl`, `continue_client` e o `client_id` da página de dispositivo nas suas próprias ligações, incluindo o `returnUrl` com que envia uma pessoa sem sessão iniciar sessão. Os [conjuntos de personalização](branding#how-a-page-finds-its-client) encontram o cliente através deles
6. O erro de um fornecedor OIDC no regresso chega a `/login?error=oidc_error&error_description=...`, com o `returnUrl` do início de sessão quando o host tem [conjuntos de personalização](branding#branding-sets), o havia e o `state` devolvido corresponde ao cookie do navegador

A sua interface tem de ser servida a partir da **mesma origem** que a API, porque:
- A autenticação por cookie utiliza `SameSite=Lax` + `HttpOnly`
- O endpoint de autorização redireciona para `/login` (relativo)
- As ligações de reposição utilizam `{Issuer}/login/reset-password`
