---
layout: default
title: API de administração
locale: pt
---

# API de administração

Os endpoints de administração exigem um token de acesso JWT com o âmbito `authagonal-admin` (configurável através de `AdminApi:Scope`).

Todos os endpoints estão sob `/api/v1/`.

## Obter o primeiro token de administração {#bootstrapping-the-first-admin-token}

Todos os endpoints `/api/v1/*` exigem um bearer token que inclua o âmbito de administração, mas a própria API de administração (e o [registo dinâmico de clientes](client-registration)) **recusa criar ou atualizar qualquer cliente que detenha esse âmbito** (`403 forbidden_scope`), pelo que um cliente criado em tempo de execução nunca consegue escalar para administrador. A única forma de emitir um token de administração é um **cliente inicializado pela configuração**: as entradas da secção de configuração `Clients:` são inseridas ou atualizadas no arranque por `ClientSeedService`, e a configuração é considerada fidedigna; a proteção contra âmbitos proibidos aplica-se apenas às APIs de tempo de execução.

Inicialize um cliente `client_credentials` com o âmbito de administração em `appsettings.json` (ou nas variáveis de ambiente / no armazenamento de segredos equivalentes):

```json
{
  "Clients": [
    {
      "Id": "admin-cli",
      "Name": "Admin CLI",
      "ClientSecret": "a-long-random-secret",
      "GrantTypes": ["client_credentials"],
      "Scopes": ["authagonal-admin"]
    }
  ]
}
```

(O `ClientSecret` é convertido em hash no arranque; forneça antes `SecretHashes` se preferir manter na configuração apenas um valor já em hash. `ClientId`/`ClientName`/`AllowedGrantTypes`/`AllowedScopes` são aceites como alternativas a `Id`/`Name`/`GrantTypes`/`Scopes`.)

Em seguida, troque as credenciais por um token no endpoint de token padrão:

```bash
curl -X POST https://auth.example.com/connect/token \
  -H "Content-Type: application/x-www-form-urlencoded" \
  -d "grant_type=client_credentials" \
  -d "client_id=admin-cli" \
  -d "client_secret=a-long-random-secret" \
  -d "scope=authagonal-admin"
```

```json
{ "access_token": "eyJhbGci...", "token_type": "Bearer", "expires_in": 1800, "scope": "authagonal-admin" }
```

A concessão `client_credentials` valida o âmbito pedido contra os `AllowedScopes` do cliente; como o cliente inicializado detém `authagonal-admin`, o token é emitido. Utilize-o como `Authorization: Bearer {access_token}` em todas as chamadas de administração:

```bash
curl https://auth.example.com/api/v1/clients -H "Authorization: Bearer eyJhbGci..."
```

Guarde o segredo do cliente inicializado no armazenamento de segredos da sua implementação; rodá-lo implica uma alteração de configuração + reinício.

## Utilizadores {#users}

### Obter utilizador {#get-user}

```
GET /api/v1/profile/{userId}
```

Devolve o perfil e ainda aquilo de que uma consola de suporte precisa para diagnosticar um problema de início de sessão:
`emailConfirmed`, `isActive`, `lockoutEnd`, `accessFailedCount`, `roles`, os
`externalLogins` associados e `hasPassword` (apenas a presença, nunca o hash). Este último é a diferença
entre "esqueceram-se da palavra-passe" e "nunca tiveram uma, iniciam sessão com SSO",
que levam a conselhos opostos.

Devolve os detalhes do utilizador, incluindo as associações de início de sessão externo. `phone` vem acompanhado de `phoneNumberConfirmed`, que indica se o número de telefone está confirmado (trazido pela [migração do Duende](migration) a partir da coluna `PhoneNumberConfirmed` da origem; é `false` em todos os outros utilizadores). Não é uma claim de token nem de userinfo: `phone_number_verified` não é emitida.

### O utilizador existe {#user-exists}

```
GET /api/v1/profile/{userId}/exists
```

Devolve `204` se o utilizador existir e `404` caso contrário (uma verificação de existência barata, sem corpo).

### Registar utilizador {#register-user}

```
POST /api/v1/profile/
Content-Type: application/json

{
  "email": "user@example.com",
  "password": "SecurePass1!",
  "firstName": "Jane",
  "lastName": "Doe"
}
```

Cria um utilizador e envia um email de verificação. Devolve `409 user_exists` se o email já estiver a ser utilizado.

Campos opcionais exclusivos do administrador: `userId` (id fornecido por quem chama; `409 user_id_in_use` em caso de colisão), `emailConfirmed` (cria o utilizador já verificado, sem enviar o email de verificação), `companyName`, `organizationId`, `phone`, `locale` e `customAttributes` (um mapa de cadeias persistido no utilizador e reencaminhado para os destinos de aprovisionamento).

`skipProvisioning: true` cria a identidade sem executar o aprovisionamento. Destina-se a uma aplicação
própria que é ELA MESMA um destino de aprovisionamento e que já está a meio de configurar este utilizador: está
a chamar aqui para emitir a identidade, não para ser contactada de volta acerca de um utilizador que está a meio de
criar. Sem isto, essa aplicação recebe o seu próprio Try para um utilizador construído a meio, que transporta apenas os
atributos que sobreviveram à ida e volta e, se recuperar, acaba por aprovisionar o utilizador duas vezes.

### Atualizar utilizador {#update-user}

```
PUT /api/v1/profile/
Content-Type: application/json

{
  "userId": "user-id",
  "firstName": "Jane",
  "lastName": "Smith",
  "organizationId": "new-org-id"
}
```

`userId` é obrigatório; todos os outros campos são opcionais, e só os campos fornecidos são atualizados. A resposta inclui `phone` e `phoneNumberConfirmed` junto dos restantes campos do perfil.

`isActive` desativa ou reativa a conta. `emailConfirmed` (também aceite como `emailVerified`)
marca o endereço como confirmado sem enviar um email de verificação, para quando a posse
tiver sido comprovada de outra forma. Também abre uma conta cujo [endereço um diretório mudou](scim#a-change-of-address),
mantendo os seus métodos de início de sessão, também quando a conta já aparece como confirmada.
Uma conta assim só é confirmada por um
pedido que indique, em `email`, o endereço a confirmar: sem ele, ou com um endereço diferente do da conta, a
resposta é `409 confirmed_email_required` e nada do pedido é aplicado. `email` não é lido para mais nada e
nunca altera o endereço.

Alterar `organizationId`, ou desativar a conta, desencadeia:
- A rotação do SecurityStamp (invalida todas as sessões por cookie no prazo de 30 minutos)
- A revogação de todos os tokens de atualização

Um bloqueio que só produz efeito no próximo início de sessão não é um bloqueio, e é por isso que a desativação revoga
em vez de esperar pela expiração.

### Pesquisar utilizadores {#search-users}

```
GET /api/v1/profile/search?q=jane&maxResults=20
```

Pesquisa por prefixo sobre os índices de email e de nome. Devolve `{ "users": [ ... ] }`. Cada utilizador inclui `phone` e `phoneNumberConfirmed`, tal como os utilizadores de [Obter utilizador por email](#get-user-by-email) e de [Listar utilizadores](#list-users).

### Obter utilizador por email {#get-user-by-email}

```
GET /api/v1/profile/by-email?email=jane@example.com
```

Pesquisa exata, distinta da pesquisa por prefixo, que pode devolver várias pessoas. Quem chama para resolver
"este endereço" em "esta conta" quer uma resposta ou nenhuma. `404` se esse utilizador não existir.

### Listar utilizadores {#list-users}

```
GET /api/v1/profile?organizationId=&count=100&continuationToken=
```

Listagem do diretório paginada por cursor; passe de volta o `continuationToken` devolvido para obter a página seguinte e
pare quando for null. Cursores em vez de deslocamentos porque o armazenamento pagina por token: um deslocamento voltaria
a varrer desde o início em cada página. Cada utilizador da página inclui `phone` e `phoneNumberConfirmed`.

### Que utilizadores existem {#which-users-exist}

```
POST /api/v1/profile/exists
Content-Type: application/json

{ "userIds": [ "a", "b", "c" ] }
```

Devolve o subconjunto que existe, mais `truncated: true` quando o pedido excedeu o limite de 500 ids, para que
quem chama seja informado de que o seu lote foi cortado, em vez de receber, sem aviso, uma resposta sobre 500 de 600. Serve para
reconciliar um conjunto de ids com o de outro sistema.

### Estado de MFA de muitos utilizadores {#mfa-status-for-many-users}

```
POST /api/v1/profile/mfa-status
Content-Type: application/json

{ "userIds": [ "a", "b", "c" ] }
```

Devolve `{ "statuses": { "a": true, "b": false }, "truncated": false }`: `true` significa que o utilizador tem pelo menos uma credencial de MFA; uma configuração por concluir não conta. Limitado a 500 ids; `truncated: true` indica que o pedido foi cortado. Serve para os indicadores "utiliza MFA" numa vista de diretório.

### Definir uma palavra-passe {#set-a-password}

```
POST /api/v1/profile/{userId}/set-password
Content-Type: application/json

{ "password": "N3w!Password" }
```

O caminho de suporte para alguém que ficou sem acesso a uma conta cujo endereço já não lhe chega. Sujeito
à política de palavras-passe. Revoga todos os tokens de atualização e roda o security stamp: uma alteração de
palavra-passe que deixa as sessões antigas em funcionamento não mudou quem pode agir como essa pessoa. Não comprova um
[endereço que um diretório mudou](scim#a-change-of-address): essa conta continua fechada até o endereço ser comprovado.

### Desbloquear um utilizador {#unlock-a-user}

```
POST /api/v1/profile/{userId}/unlock
```

Limpa o bloqueio e a respetiva contagem de tentativas falhadas, deixando a pessoa voltar a entrar já, em vez de quando o
bloqueio acabar por expirar.

Definir palavra-passe, desbloquear e atualizar: uma alteração que coincide com outra escrita na conta é aplicada de novo sobre a conta tal como esta então se encontra, e responde `409` `concurrent_update` se a conta continuar a mudar. Uma mudança de organização ou uma desativação que receba esta resposta já revogou os tokens de atualização. Do mesmo modo, uma definição de palavra-passe que receba esta resposta já terminou as ligações de reposição da conta: termina-as antes de escrever, para que uma ligação seguida entretanto não possa substituir a palavra-passe. Um campo enviado com o valor que a conta tinha quando o pedido a leu fica como a outra escrita o deixou, e um `emailConfirmed: true` enviado para um endereço do qual a conta entretanto saiu não é aplicado (quando foi um diretório a mudá-lo, a resposta é `409 confirmed_email_required`).

### Eliminar utilizador {#delete-user}

```
DELETE /api/v1/profile/{userId}
```

Elimina o utilizador, revoga todas as concessões e desaprovisiona-o de todas as aplicações a jusante (na medida do possível).

### Confirmar email {#confirm-email}

```
POST /api/v1/profile/confirm-email?token={token}
```

Marca o endereço como confirmado, com o token de um email de verificação. Também abre uma conta cujo [endereço um diretório mudou](scim#a-change-of-address), mantendo os seus métodos de início de sessão.

### Enviar email de verificação {#send-verification-email}

```
POST /api/v1/profile/{userId}/send-verification-email
```

Envia por email a ligação que confirma o endereço; `400 already_confirmed` quando já está confirmado. A ligação vai para o endpoint público `/api/auth/confirm-email`, pelo que segui-la não abre uma conta cujo [endereço um diretório mudou](scim#a-change-of-address).

### Associar identidade externa {#link-external-identity}

```
POST /api/v1/profile/{userId}/identities
Content-Type: application/json

{
  "provider": "saml:acme-azure",
  "providerKey": "external-user-id",
  "displayName": "Acme Corp Azure AD"
}
```

### Desassociar identidade externa {#unlink-external-identity}

```
DELETE /api/v1/profile/{userId}/identities/{provider}/{externalUserId}
```

Codifique `provider` e `externalUserId` para URL: um valor que contenha `/` é enviado com `%2F`, e um que contenha os próprios caracteres `%2F`, com `%252F`. Só é removida uma ligação que nomeie este usuário; a resposta é `204`, houvesse ou não alguma.

### Listar as organizações de um usuário {#list-a-users-organizations}

```
GET /api/v1/profile/{userId}/organizations
```

Devolve `{ "items": [ { "organizationId", "slug", "name", "status", "roles", "groupRoles" } ] }`: cada organização da qual o usuário tem uma associação, seja qual for o status, exceto `removed`. `groupRoles`, as funções que os [grupos SCIM](scim#groups) do usuário dão, é omitido quando está vazio. Uma associação cuja organização não existe mais é omitida.

### Convidar um usuário {#invite-user}

```
POST /api/v1/profile/invite
Content-Type: application/json

{
  "email": "ada@acme.com",
  "firstName": "Ada",
  "lastName": "Lovelace",
  "locale": "en",
  "organizationId": "org_0123456789abcdef0123456789abcdef",
  "organizationRoles": ["Auditor"]
}
```

Somente `email` é obrigatório. Cria a conta (não confirmada, sem senha utilizável) e envia por e-mail um link de uso único, válido por 7 dias, para `/accept-invite`. Com `organizationId` (o id da organização, não o slug), o convite é para essa organização: é gravada uma associação `invited` com `organizationRoles`, que passa a `active` quando o convidado define uma senha. O e-mail é redigido no primeiro `Accept-Language` da sua requisição que a biblioteca inclui, senão em `locale` e, senão, em inglês. Veja [Organizações](organizations#inviting-people).

Devolve `200` com `{ "userId": "...", "email": "ada@acme.com" }` (endereço em minúsculas). Uma falha é `{ "error", "error_description" }`:

| Status | `error` | Quando |
|---|---|---|
| 400 | `email_required` | `email` está ausente ou em branco |
| 400 | `invalid_email` | `email` não é um endereço utilizável |
| 400 | `invalid_role` | um papel da organização começa com `tenant:` ou `platform:` |
| 404 | `organization_not_found` | `organizationId` não designa nenhuma organização |
| 409 | `user_already_exists` | o endereço já tem uma conta |

### Reenviar o convite {#resend-invite}

```
POST /api/v1/profile/{userId}/resend-invite
```

Gera um link novo e o envia. Devolve `200` com `{ "sent": true }`. `404 user_not_found` para um usuário desconhecido, `400 already_accepted` depois que o endereço é confirmado (use uma redefinição de senha, cujo e-mail só é enviado a uma conta que tem senha) e `502 invite_email_failed` quando o e-mail não pode ser enviado. Enquanto uma [mudança de endereço](scim#a-change-of-address) feita por um diretório não está comprovada, não há `already_accepted`, confirmado ou não: o que a conta tinha é removido e o link é enviado ao novo endereço. Quando nenhuma palavra-passe permite iniciar sessão nesse endereço, porque o seu domínio está encaminhado para uma ligação da empresa ou uma [regra de login](organizations#sign-in-rules) exclui a palavra-passe, a resposta é antes `409 address_confirmation_required` e nada é removido: [confirme o endereço](scim#what-an-administrator-can-do) (`PUT /api/v1/profile` com `emailConfirmed: true` e esse endereço como `email`). Toda conta que ainda não está confirmada recebe a mesma resposta quando uma regra de login no domínio do seu endereço exclui a palavra-passe: nada é removido e nada é enviado por correio. Quando um início de sessão da empresa já criou uma segunda conta para a mesma pessoa, junte as duas. Pegue no `provider` e no `providerKey` que a segunda conta indica em `externalLogins`, acrescente-os à primeira conta com [Associar identidade externa](#link-external-identity) e confirme o endereço da primeira conta se ainda não estiver comprovado. O início de sessão da empresa passa então a abrir a primeira conta, e a segunda conta pode ser eliminada. Quando o endereço nunca foi confirmado e não há na conta nenhuma aceitação registada para o endereço que tem agora, são primeiro removidos a palavra-passe, os inícios de sessão externos, os segundos fatores, as sessões e os grants que ela tenha, exceto as ligações de palavra-passe e de convite já enviadas. Uma conta de uma versão anterior ainda por confirmar não tem esse registo, a não ser que um início de sessão através de uma ligação de confiança o tenha feito desde a atualização; até lá, isso inclui a que aceitou um convite na v0.32.0 apenas iniciando sessão através de uma ligação: o reenvio recomeça-a do zero e a pessoa volta a aceitar a partir do e-mail. Ver [Organizações](organizations).

## Gestão de MFA {#mfa-management}

### Obter estado de MFA {#get-mfa-status}

```
GET /api/v1/profile/{userId}/mfa
```

Devolve o estado de MFA e os métodos inscritos de um utilizador.

### Repor toda a MFA {#reset-all-mfa}

```
DELETE /api/v1/profile/{userId}/mfa
```

Remove todas as credenciais de MFA e define `MfaEnabled=false`. O utilizador terá de voltar a inscrever-se, se tal for exigido.

### Remover uma credencial de MFA específica {#remove-specific-mfa-credential}

```
DELETE /api/v1/profile/{userId}/mfa/{credentialId}
```

Remove uma credencial de MFA específica (por exemplo, um autenticador perdido). Se o último método principal for removido, a MFA é desativada.

## Fornecedores de SSO {#sso-providers}

### Fornecedores SAML {#saml-providers}

```
POST   /api/v1/saml/connections                    # Create
GET    /api/v1/saml/connections/{connectionId}     # Get one
PUT    /api/v1/saml/connections/{connectionId}     # Update (partial: only supplied fields change)
DELETE /api/v1/saml/connections/{connectionId}     # Delete
```

A criação exige `connectionName`, `entityId` e **exatamente um de** `metadataLocation` (um URL de metadados) ou `metadataXml` (metadados do IdP colados, para IdPs sem URL de metadados; são validados por análise e condensados ao guardar). Opcionais: `nameIdFormat` (omita-o para a predefinição emailAddress, `"none"` para omitir a NameIDPolicy, recomendado para ADFS, ou um URN de formato de NameID), `signAuthnRequests`, `iconUrl`, `allowedDomains`, `disableJitProvisioning`, `organizationId`, `allowUnstatedAuthTime` (predefinição `false`, também aceite na atualização, consulte [um fornecedor que não diz quando autenticou o utilizador](auth-api#a-provider-that-does-not-say-when-it-authenticated-the-user)). Cada ligação recebe um par de chaves de SP gerado pelo servidor, que nunca é devolvido pela API. Consulte [SAML](saml) para mais detalhes.

`organizationId` circunscreve a ligação a uma [organização](organizations): só é oferecida quando essa organização está selecionada, os seus `allowedDomains` só são correspondidos dentro dela (e *não* são escritos no índice de domínios de SSO de todo o inquilino), e todas as pessoas que iniciam sessão através dela tornam-se membros da mesma. Omitido ou `null` = uma ligação ao nível do inquilino. Uma organização que não exista devolve `400 unknown_organization`. Na atualização, `null` (o campo ausente) deixa o âmbito inalterado, `""` devolve a ligação ao nível do inquilino, e qualquer das direções reescreve o índice de domínios em conformidade. Consulte [Ligações com âmbito de organização](self-service-sso#organisation-scoped-connections).

### Fornecedores OIDC {#oidc-providers}

```
POST   /api/v1/oidc/connections                    # Create
GET    /api/v1/oidc/connections/{connectionId}     # Get one
PUT    /api/v1/oidc/connections/{connectionId}     # Update allowUnstatedAuthTime
DELETE /api/v1/oidc/connections/{connectionId}     # Delete
```

A criação exige `connectionName`, `metadataLocation`, `clientId`, `clientSecret`, `redirectUrl`. Opcionais: `iconUrl`, `allowedDomains`, `passthroughParams`, `organizationId` (com o mesmo significado que numa ligação SAML, acima), `allowUnstatedAuthTime` (predefinição `false`). O segredo do cliente está protegido em repouso e nunca é devolvido. A rota de atualização aceita apenas `allowUnstatedAuthTime`: um campo que não conhece é ignorado, como na rota de atualização SAML, e um campo omitido fica como está. Consulte [Federação OIDC](oidc-federation).

Uma conexão SAML ou OIDC **no nível do locatário** também aceita `registrationDomains`, uma lista de domínios de e-mail: no registro, um endereço em um deles (ou em um subdomínio) é encaminhado a essa conexão com `409 sso_required` e uma `redirectUrl` que leva o endereço como `loginHint`. Assim, uma política como `["acme.com", "acme.co.uk"]` vira configuração. Cada entrada é aparada, convertida para minúsculas e deduplicada, e deve ser um domínio simples (`400 invalid_domain`). É definida na criação, substituída na atualização quando informada (omiti-la a deixa como está) e lida de volta como `registrationDomains`. A lista de uma conexão OIDC é fixada na criação: a rota de atualização dela só aceita `allowUnstatedAuthTime`. Uma conexão própria da organização não pode ter nenhum: `400 invalid_request`. Ao contrário de `allowedDomains`, nunca recusa um login com senha; veja [Domínios de registro](organizations#registration-domains).

### Domínios de SSO {#sso-domains}

```
GET    /api/v1/sso/domains                 # List all
```

## Clientes {#clients}

Gira clientes OAuth em tempo de execução. Todas as rotas exigem a política `IdentityAdmin` (o âmbito de administração).

```
GET    /api/v1/clients              # List all clients
GET    /api/v1/clients/{clientId}   # Get one client
POST   /api/v1/clients              # Create a client
PUT    /api/v1/clients/{clientId}   # Update a client
DELETE /api/v1/clients/{clientId}   # Delete a client
```

### Criar / atualizar cliente {#create--update-client}

```
POST /api/v1/clients
Content-Type: application/json

{
  "clientId": "my-app",
  "clientName": "My Application",
  "allowedGrantTypes": ["authorization_code"],
  "redirectUris": ["https://app.example.com/callback"],
  "allowedScopes": ["openid", "profile", "email"]
}
```

`POST` devolve `409` se o cliente já existir. `PUT` atualiza um cliente existente (`404` se não for encontrado); na atualização, só os âmbitos recém-adicionados são verificados quanto a escalada.

Notas:

- **Os hashes dos segredos nunca são devolvidos.** `clientSecretHashes` é removido de todas as respostas (listar, obter, criar, atualizar). Na atualização, omitir `clientSecretHashes` preserva o segredo guardado; fornecer novos hashes roda-o.
- **O âmbito de administração não pode ser concedido a um cliente.** Pedir `AdminApi:Scope` (predefinição `authagonal-admin`) em `allowedScopes` devolve `403 forbidden_scope`; nenhum cliente pode deter o âmbito de administração, caso contrário um cliente `client_credentials` poderia emitir tokens de administração indefinidamente.
- Adicionar âmbitos que quem chama não tem permissão para conceder devolve `403`.
- **`brandingSet`** indica o [conjunto de personalização](#branding-sets) que as páginas de início de sessão do cliente usam. Num `PUT`, omiti-lo mantém o valor guardado, e `null` ou `""` limpa-o. Um nome que não seja de nenhum conjunto é recusado com `400 invalid_request`. Isso só é verificado quando o pedido envia o campo, pelo que um cliente cujo conjunto foi eliminado ainda pode ser editado. Um `PUT` que devolve o registo inteiro também envia o campo.

## Âmbitos {#scopes}

Gira âmbitos OAuth personalizados em tempo de execução. Consulte [Âmbitos OAuth](scopes) para o modelo completo de âmbitos.

```
GET    /api/v1/scopes           # List all scopes
GET    /api/v1/scopes/{name}    # Get one scope
POST   /api/v1/scopes           # Create a scope
PUT    /api/v1/scopes/{name}    # Update a scope (only supplied fields change)
DELETE /api/v1/scopes/{name}    # Delete a scope
```

```
POST /api/v1/scopes
Content-Type: application/json

{
  "name": "billing.read",
  "displayName": "Billing, read-only",
  "description": "View invoices and payment history",
  "userClaims": ["billing_plan"]
}
```

Devolve `201` na criação (`409` se o âmbito já existir), o JSON do âmbito em obter/atualizar e `204` na eliminação.

## Conjuntos de personalização {#branding-sets}

Faça a gestão dos [conjuntos de personalização](branding#branding-sets) em tempo de execução. Todas as rotas exigem a política `IdentityAdmin`. Uma alteração aparece na página de início de sessão seguinte que for servida.

```
GET    /api/v1/branding-sets           # List all sets
GET    /api/v1/branding-sets/{name}    # Get one set
POST   /api/v1/branding-sets           # Create a set
PUT    /api/v1/branding-sets/{name}    # Replace a set's branding
DELETE /api/v1/branding-sets/{name}    # Delete a set
```

```
POST /api/v1/branding-sets
Content-Type: application/json

{
  "name": "reader",
  "branding": { "appName": "Reader", "primaryColor": "#0f766e" }
}
```

Um conjunto é devolvido assim:

```json
{
  "name": "reader",
  "branding": { "appName": "Reader", "primaryColor": "#0f766e" },
  "createdAt": "2026-01-15T09:30:00+00:00",
  "updatedAt": "2026-01-15T09:30:00+00:00"
}
```

| Rota | Sucesso | Erros |
|---|---|---|
| `GET /` | `200` `{ "brandingSets": [ ... ] }` | |
| `GET /{name}` | `200`, o conjunto | `404` |
| `POST /` | `201`, o conjunto, com um cabeçalho `Location` | `400 invalid_request`, `409 branding_set_exists` |
| `PUT /{name}` | `200`, o conjunto | `404`, `400 invalid_request` |
| `DELETE /{name}` | `204` | `404` |

- `name` tem de 1 a 64 letras ASCII, dígitos, `-`, `_` e `.`, começa por uma letra ou um dígito e distingue maiúsculas de minúsculas.
- `branding` é um objeto JSON no [formato do `branding.json`](branding#options). `PUT` recebe `{ "branding": { ... } }` e substitui o documento inteiro.
- `branding` tem no máximo 32 000 caracteres de JSON. Um mais longo dá `400 invalid_request`, e `error_description` indica o limite.
- `400 invalid_request` é para um nome inválido, um `branding` que não é um objeto, ou uma chave conhecida com um valor do tipo errado, caso em que `error_description` indica a chave. As outras chaves são guardadas e não têm efeito.
- Um conjunto pode ser eliminado enquanto há clientes que o indicam. As páginas deles voltam à personalização do inquilino.
- Um anfitrião que não regista nenhum `IBrandingSetStore` responde `501 not_supported` nas cinco rotas e recusa o `brandingSet` de um cliente com `400 invalid_request`.

## Aplicações de aprovisionamento {#provisioning-apps}

Gira os destinos de aprovisionamento a jusante em tempo de execução. Todas as rotas exigem a política `IdentityAdmin`.

```
GET    /api/v1/provisioning/apps               # List apps (also returns the configured limit)
POST   /api/v1/provisioning/apps               # Create an app
PUT    /api/v1/provisioning/apps/{appId}       # Update an app
DELETE /api/v1/provisioning/apps/{appId}       # Delete an app
POST   /api/v1/provisioning/apps/{appId}/test  # Send a test /try call to the app's callback
```

### Criar / atualizar aplicação de aprovisionamento {#create--update-provisioning-app}

```
POST /api/v1/provisioning/apps
Content-Type: application/json

{
  "name": "Backend",
  "callbackUrl": "https://api.example.com/provisioning",
  "apiKey": "secret-api-key",
  "tryTimeoutSeconds": 30,
  "receiveGroups": false
}
```

- `name` e `callbackUrl` são obrigatórios; `callbackUrl` tem de ser um URL `http(s)` absoluto.
- `tryTimeoutSeconds` é ajustado ao intervalo 5–300.
- **A chave de API nunca é devolvida.** As respostas expõem `hasApiKey` (um booleano) em vez da própria chave. Na atualização, omitir `apiKey` deixa-a inalterada, uma cadeia vazia limpa-a e um valor substitui-a.
- `receiveGroups` envia à aplicação os [callbacks de grupos](provisioning#group-callbacks). Predefinição `false`; uma atualização que o omita deixa-o inalterado. Cada aplicação listada o mostra.
- A criação está sujeita a uma quota configurável por implementação (`IProvisioningAppQuota`); excedê-la devolve `400 provisioning_app_limit`. A resposta da listagem inclui o `limit` atual.

### Testar uma aplicação de aprovisionamento {#test-a-provisioning-app}

```
POST /api/v1/provisioning/apps/{appId}/test
```

Envia um `POST {callbackUrl}/try` sintético com um payload de exemplo (e a chave de API da aplicação como bearer token, se estiver definida) e devolve `{ success, statusCode, body }` para que possa verificar a conectividade a partir da interface de administração.

## Funções {#roles}

### Listar funções {#list-roles}

```
GET /api/v1/roles
```

### Obter função {#get-role}

```
GET /api/v1/roles/{roleId}
```

### Criar função {#create-role}

```
POST /api/v1/roles
Content-Type: application/json

{
  "name": "admin",
  "description": "Administrator role"
}
```

### Atualizar função {#update-role}

```
PUT /api/v1/roles/{roleId}
Content-Type: application/json

{
  "name": "admin",
  "description": "Updated description"
}
```

### Eliminar função {#delete-role}

```
DELETE /api/v1/roles/{roleId}
```

### Atribuir função a um utilizador {#assign-role-to-user}

```
POST /api/v1/roles/assign
Content-Type: application/json

{
  "userId": "user-id",
  "roleName": "admin"
}
```

A atribuição é feita pelo **nome da função**, não pelo id da função. Devolve a lista de funções atualizada do utilizador.

### Retirar função a um utilizador {#unassign-role-from-user}

```
POST /api/v1/roles/unassign
Content-Type: application/json

{
  "userId": "user-id",
  "roleName": "admin"
}
```

### Obter as funções de um utilizador {#get-users-roles}

```
GET /api/v1/roles/user/{userId}
```

### Utilizadores com uma função {#users-in-a-role}

```
GET /api/v1/roles/{roleName}/users?maxResults=200
```

O inverso do anterior (quem detém esta função), respondido a partir de um índice de membros de funções em vez de
ler todos os utilizadores. Devolve `{ "roleName": "...", "members": [ { "userId", "email", "firstName",
"lastName", "roles" } ] }`; cada membro transporta o seu conjunto completo de funções, porque uma consola que lista uma
função quase sempre quer mostrar o que mais os seus membros têm.

`404 role_not_found` para uma função que não existe, em vez de uma lista vazia: "ninguém detém isto"
e "escreveu mal o nome da função" são problemas diferentes. `501 not_supported` se o armazenamento
configurado não indexar os membros das funções, pela mesma razão: uma lista de membros vazia seria lida como
"ninguém administra isto".

As contas escritas antes de o índice existir são invisíveis para ele até serem reindexadas
(`IUserStore.ReindexUserAsync`, que insere ou atualiza as associações de um utilizador a funções sem remover nenhuma).

## Organizações {#organizations}

As organizações, seus membros e seus domínios de e-mail (veja [Organizações](organizations) para o que significam). As falhas são `{ "error": "<code>", "error_description": "..." }` com status `400` (entrada inválida), `404` (não encontrado) ou `409` (conflito).

As listagens são paginadas com `?cursor={cursor}&limit={limit}`: `limit` é limitado a 1..200 (padrão 50) e a resposta é `{ "items": [...], "nextCursor": "..." }`, com `nextCursor` nulo na última página. Devolva `nextCursor` sem modificação; um cursor que a listagem não emitiu é `400 invalid_cursor`.

Uma organização é `{ "id", "slug", "name", "brandingJson", "metadata", "enabled", "requireMembershipForTokens", "allowAutoMembership", "createdAt", "updatedAt", "domains", "signInRules" }`. `signInRules` é a [regra de login](#sign-in-rules) da organização, `null` quando não há nenhuma; ela só muda por estas rotas, nunca por uma atualização. `domainsCheckedAt`, quando a [nova verificação](organizations#re-checking-a-verified-domain) consultou pela última vez em conjunto os domínios sãos sem data própria, é omitido até a verificação o definir; uma atualização não o pode alterar. Um domínio cuja verificação não foi concluída na execução que o definiu tem um `lastConfirmedAt` próprio quando a linha da organização tinha espaço para ele. `scim`, as [configurações SCIM](#scim-settings) da organização, é omitido quando não há nenhuma, e também só muda pelas suas próprias rotas.

### Listar organizações {#list-organizations}

```
GET /api/v1/organizations?cursor={cursor}&limit={limit}
```

`200`, ordenadas por id. `400 invalid_cursor`.

### Criar uma organização {#create-organization}

```
POST /api/v1/organizations
Content-Type: application/json

{
  "slug": "acme",
  "name": "Acme Corp",
  "brandingJson": "{\"appName\":\"Acme\",\"primaryColor\":\"#1a56db\"}",
  "enabled": true,
  "requireMembershipForTokens": true,
  "allowAutoMembership": false,
  "metadata": { "plan": "enterprise" }
}
```

`slug` e `name` são obrigatórios; o restante é opcional e mantém o padrão da organização se omitido. `brandingJson` é uma cadeia que contém um objeto JSON. Devolve `201` com um cabeçalho `Location` e a organização; seu `id` é `org_` seguido de 32 dígitos hexadecimais.

| Status | `error` | Quando |
|---|---|---|
| 400 | `slug_required` | `slug` está ausente ou em branco |
| 400 | `slug_invalid` | `slug` não tem de 1 a 64 letras minúsculas, dígitos e hífens internos |
| 400 | `name_required` | `name` está ausente ou em branco |
| 400 | `invalid_branding_json` | `brandingJson` não é um objeto JSON |
| 400 | `organization_too_large` | a organização, com a sua marca e os seus metadados, é maior do que o provedor de armazenamento comporta; nada é criado |
| 409 | `slug_taken` | outra organização tem o valor como slug ou como id, inclusive numa criação concorrente |

### Obter uma organização {#get-organization}

```
GET /api/v1/organizations/{idOrSlug}
```

`200`, buscada primeiro por id e depois por slug. `404 organization_not_found`.

### Atualizar uma organização {#update-organization}

```
PUT /api/v1/organizations/{id}
Content-Type: application/json

{ "name": "Acme Corporation", "enabled": true }
```

Todos os campos são opcionais e alteram apenas a si mesmos: `name`, `brandingJson`, `enabled`, `requireMembershipForTokens`, `allowAutoMembership` e `metadata` (substituído por inteiro; `{}` remove todas as chaves, exceto `legacyOrganizationId`, que o backfill grava e que sobrevive a qualquer substituição). `slug` é aceito apenas para ser recusado quando difere. Devolve `200` com a organização. `404 organization_not_found`, `400 slug_immutable`, `400 invalid_branding_json`, `400 organization_too_large` (a organização é deixada como estava).

### Excluir uma organização {#delete-organization}

```
DELETE /api/v1/organizations/{id}
```

Exclui todas as associações e depois a organização. Excluir uma organização também exclui os seus grupos SCIM `organization:{orgId}` e revoga os seus tokens SCIM com escopo de organização. `204`; `404 organization_not_found`.

### Listar membros {#list-members}

```
GET /api/v1/organizations/{id}/members?cursor={cursor}&limit={limit}
```

Uma página, ordenada por id de usuário, de `{ "organizationId", "userId", "email", "name", "status", "roles", "groupRoles", "scim", "createdAt", "updatedAt" }`; `email` e `name` vêm do registro do usuário e são nulos quando ele não existe mais. `roles` são as funções que esta API define. `groupRoles` são as que os [grupos SCIM](scim#groups) do membro dão, omitidas quando vazias. `scim` é `{ "userName", "refusedUserName", "externalId", "createdAccount", "roleNames", "turnedOff" }`, o nome que o [diretório](scim#members) da organização dá ao membro, omitido quando o SCIM nunca vinculou a associação. Dentro dele, `userName`, `refusedUserName`, `externalId` e `roleNames` são omitidos quando não estão definidos, e `turnedOff` quando é false. `turnedOff` é true quando o diretório enviou `active: false` para alguém que nunca foi membro e que ele não poderia ter admitido. `404 organization_not_found`, `400 invalid_cursor`. Uma associação [`removed`](organizations#granting-membership) não é listada e não pode ser atualizada (`404 membership_not_found`). Adicionar a pessoa substitui-a, e [removê-la](#remove-member) limpa o `organizationId` da conta quando ele nomeia esta organização.

### Adicionar um membro {#add-member}

```
POST /api/v1/organizations/{id}/members
Content-Type: application/json

{ "userId": "user-id", "status": "active", "roles": ["Auditor"] }
```

Designa um usuário existente por `userId` (verificado primeiro) ou por `email`. `status` é `invited`, `active` (padrão) ou `suspended`; `roles` é opcional. Devolve `201` com um cabeçalho `Location` e a associação. Uma função é qualquer nome que o anfitrião use, como `Member`, `Administrator` ou `AccountOwner`; chega ao claim `roles` do membro e passa a verificação de um âmbito condicionado por funções em `/connect/authorize` (ver [Âmbitos condicionados por funções na autorização](organizations#role-gated-scopes-at-authorize)).

| Status | `error` | Quando |
|---|---|---|
| 404 | `organization_not_found` | essa organização não existe |
| 404 | `user_not_found` | nem `userId` nem `email` designam um usuário |
| 409 | `membership_exists` | o usuário já é membro |
| 409 | `membership_changed` | a associação mudou ou foi removida enquanto era escrita, e não existe nenhuma; envie-a de novo |
| 400 | `invalid_role` | um papel começa com `tenant:` ou `platform:` |
| 400 | `invalid_status` | `status` não é nenhum dos três |

### Atualizar um membro {#update-member}

```
PUT /api/v1/organizations/{id}/members/{userId}
Content-Type: application/json

{ "status": "suspended", "roles": [] }
```

Ambos os campos são opcionais. Devolve `200` com a associação. Uma alteração só das funções aciona `organization.member.roles_changed`, e uma alteração de estado aciona `organization.member.invited`, `organization.member.joined` ou `organization.member.suspended`, quando os eventos estão ativados. `404 membership_not_found`, `400 invalid_status`, `400 invalid_role`, `409 membership_changed` (a associação continuou a mudar enquanto esta atualização era escrita; envie-a de novo).

### Remover um membro {#remove-member}

```
DELETE /api/v1/organizations/{id}/members/{userId}
```

`204`; `404 membership_not_found`. O usuário também é removido dos grupos SCIM da organização; nenhum [callback de grupos](provisioning#group-callbacks) é enviado.

### Adicionar um domínio {#add-domain}

```
POST /api/v1/organizations/{id}/domains
Content-Type: application/json

{ "domain": "acme.com" }
```

Reivindica o domínio, não verificado. O domínio é primeiro convertido para minúsculas e tem os espaços aparados, e deve ser um nome simples como `acme.com`. Devolve `201` com um cabeçalho `Location` e `{ "domain", "verified", "verifiedAt", "createdAt", "lastConfirmedAt", "firstMissedAt", "lastMissedAt", "missedChecks", "lapsedAt", "recordName", "recordValue" }`; publique um registro TXT em `recordName` com o valor `recordValue` (veja [Verificação de domínios](organizations#domain-verification)).

Para registrar o domínio como verificado na hora e sem prova de DNS (um host que tem a própria prova ou que traz domínios verificados de outro sistema), acrescente `"verified": true`:

```
POST /api/v1/organizations/{id}/domains
Content-Type: application/json

{ "domain": "acme.com", "verified": true }
```

`VerifiedAt` é definido de imediato, tanto em uma reivindicação nova quanto em uma não verificada que já existia, que de outro modo daria `409 domain_exists`; um domínio já verificado é devolvido sem alteração. A resposta tem a mesma forma `201`, com `verified: true`. O domínio de outra organização continua dando `409 domain_taken`, e sem o indicador uma reivindicação continua não verificada. A linha de auditoria é `organization.domain_added` (reivindicação nova) ou `organization.domain_verified` (reivindicação existente); o detalhe termina em `proof=none`. Uma reivindicação registrada assim não mantém token de verificação, por isso o seu `recordValue` é uma cadeia vazia: não há registro a publicar.

| Status | `error` | Quando |
|---|---|---|
| 404 | `organization_not_found` | essa organização não existe |
| 400 | `domain_invalid` | não é um nome de domínio simples |
| 409 | `domain_exists` | esta organização já o reivindica |
| 409 | `domain_taken` | outra organização o reivindica, verificado ou não |
| 400 | `organization_too_large` | a organização com este domínio é maior do que o provedor de armazenamento comporta |

### Verificar um domínio {#verify-domain}

```
POST /api/v1/organizations/{id}/domains/{domain}/verify
```

Consulta o registro TXT. Devolve `200` com o domínio (`verified: true`), inclusive quando já estava verificado; um domínio expirado é consultado de novo e a expiração é anulada. `404 organization_not_found`, `404 domain_not_found`, `400 organization_too_large`, `409 domain_taken` e `409 verification_failed` quando o registro está ausente ou incorreto; seu `error_description` dá o nome e o valor a publicar e o que foi encontrado. Também responde `409 verification_failed` quando o token da reivindicação já não é o que foi consultado, por exemplo quando o domínio foi removido e adicionado de novo entretanto; uma organização desativada ou eliminada, ou um domínio removido, enquanto o `verify` estava em curso, assim permanecem.

### Remover um domínio {#remove-domain}

```
DELETE /api/v1/organizations/{id}/domains/{domain}
```

`204`. Os membros não são tocados. `404 organization_not_found`, `404 domain_not_found`, `400 organization_too_large`.

### Listar eventos de organização {#list-organization-events}

```
GET /api/v1/organizations/{id}/events?cursor={cursor}&limit={limit}
```

Os [eventos de organização](organizations#organization-events) registados da organização, como uma página de eventos, **do mais recente para o mais antigo**: o inverso da ordem em que foram confirmados no store de eventos e entregues, nunca ordenados por `occurredAt` nem por `version`. Paginados como [Listar membros](#list-members) (`limit` é limitado a 1..200, 50 por omissão; a resposta é `{ "items": [...], "nextCursor": "..." }`, com `nextCursor` nulo na última página) e atrás da mesma autorização de administração. Um item é `{ "id", "type", "organizationId", "version", "occurredAt", "organization", "membership", "domain" }`, onde `type` é um dos dez tipos de evento (`organization.created`, `organization.updated`, `organization.deleted`, `organization.member.invited`, `organization.member.joined`, `organization.member.suspended`, `organization.member.removed`, `organization.member.roles_changed`, `organization.domain.verified`, `organization.domain.removed`) e `organization`, `membership` e `domain` estão definidos conforme o tipo indica. Os eventos entregues são conservados durante `OrganizationEventOptions.Retention` (30 dias por omissão); os não entregues, até serem entregues. Uma organização eliminada continua a devolver os seus eventos registados, com o evento `organization.deleted` primeiro (os mais recentes primeiro), até serem depurados (um evento entregue sai `Retention` depois do seu `occurredAt`); `organization_not_found` só é devolvido para um id sem organização, sem cursor e sem eventos. `organization`, `membership` e `domain` são `null` onde o tipo não define nenhum, e são os modelos armazenados, em camelCase, tal como o destino do anfitrião os recebe, não os corpos de resposta da API de administração: a `organization` de um evento traz `displayName` onde `GET /organizations/{id}` traz `name`, e um `domain` é `{ "domain", "verificationToken", "createdAt", "verifiedAt" }` onde o da API de administração é `{ "domain", "verified", "verifiedAt", "createdAt", "recordName", "recordValue" }`.

| Estado | `error` | Quando |
|---|---|---|
| 404 | `organization_not_found` | não existe tal organização, o pedido não traz cursor e não há eventos registados para o id |
| 404 | `organization_events_not_enabled` | os eventos de organização não estão ativados: o anfitrião não chamou `AddAuthagonalOrganizationEvents` |
| 400 | `invalid_cursor` | um cursor que a listagem não emitiu |

### Regras de login {#sign-in-rules}

```
GET    /api/v1/organizations/{id}/sign-in-rules    # Show
PUT    /api/v1/organizations/{id}/sign-in-rules    # Set (replaces the whole rule)
DELETE /api/v1/organizations/{id}/sign-in-rules    # Clear
```

Quais métodos os membros de uma organização podem usar, e de quais locatários do Entra e domínios hospedados; o que uma regra faz está em [Regras de login](organizations#sign-in-rules). O corpo de `PUT` e a resposta de `GET` e `PUT`:

```json
{
  "methods": ["password", "entra"],
  "tenantPins": { "entra": ["a-tenant-guid"] },
  "hostedDomainPins": ["google"]
}
```

`methods` lista `password`, `passkey` e ids de conexão (no nível do locatário ou próprias da organização); `tenantPins` associa um id de conexão de `methods` aos seus ids de locatário do Entra; `hostedDomainPins` lista ids de conexão de `methods`. Os dois pins são opcionais e vazios por padrão. `PUT` apara cada valor, remove repetições e responde `200` com a regra armazenada. `GET` responde `404 sign_in_rules_not_found` enquanto a organização não tiver nenhuma (o `GET` da própria organização mostra `signInRules` como `null`), e `DELETE` responde `204` e é idempotente. Cada gravação é auditada como `organization.sign_in_rules_set` ou `organization.sign_in_rules_cleared` e vale na hora na instância que a atendeu.

| Status | `error` | Quando |
|---|---|---|
| 404 | `organization_not_found` | não existe essa organização |
| 400 | `invalid_sign_in_rules` | `PUT` sem corpo |
| 400 | `methods_required` | `methods` está vazio |
| 400 | `unknown_method` | um método não é `password`, nem `passkey`, nem uma conexão que esta organização possa usar |
| 400 | `invalid_pin` | um pin nomeia uma conexão que não está em `methods` ou que não é OIDC |
| 400 | `sign_in_rules_too_large` | a regra ocupa mais de 30.000 caracteres de JSON |
| 400 | `invalid_tenant_id` | um id de locatário está vazio, ou uma conexão em `tenantPins` não lista nenhum |

### Configurações SCIM {#scim-settings}

```
GET    /api/v1/organizations/{id}/scim    # Show
PUT    /api/v1/organizations/{id}/scim    # Set (replaces all the settings)
DELETE /api/v1/organizations/{id}/scim    # Clear
```

O que o [diretório SCIM](scim#organization-scoped-scim) de uma organização precisa: os seus locatários em [emissores externos](scim#external-issuers) e os seus nomes de funções. O corpo de `PUT` e a resposta de `GET` e `PUT`:

```json
{
  "externalTenants": [{ "issuer": "entra-v1", "tenantId": "a-tenant-guid" }],
  "roleMap": { "OrgAdmin": ["Administrator"], "User": ["Member"] },
  "defaultRole": "Member",
  "groupRoles": { "Billing team": ["Auditor"] }
}
```

Todas as propriedades são opcionais, e uma que não esteja definida é omitida da resposta. `issuer` é o `Name` de um emissor configurado. `DELETE` responde `204` e é idempotente. Uma alteração se aplica à próxima requisição SCIM em todas as instâncias, e `PUT` e `DELETE` recalculam as funções de grupo dos membros. As gravações são auditadas como `organization.scim_settings_set` e `organization.scim_settings_cleared`.

| Status | `error` | Quando |
|---|---|---|
| 404 | `organization_not_found` | não existe essa organização |
| 404 | `scim_settings_not_found` | `GET`, e a organização não tem configurações |
| 400 | `invalid_scim_settings` | `PUT` não tem corpo, ou há um nome vazio em `roleMap` ou `groupRoles` |
| 400 | `unknown_issuer` | `issuer` não é um emissor configurado |
| 400 | `invalid_tenant_id` | um `tenantId` está vazio |
| 400 | `invalid_role` | uma função está vazia |
| 400 | `role_reserved` | uma função começa por `tenant:` ou `platform:` |
| 400 | `scim_settings_too_large` | as configurações ocupam mais de 30 000 caracteres de JSON |
| 409 | `scim_tenant_taken` | outra organização detém o locatário desse emissor (comparação sem diferenciar maiúsculas de minúsculas) |

### Criar organizações por backfill {#backfill-organizations}

```
POST /api/v1/organizations/backfill
Content-Type: application/json

{ "dryRun": true }
```

Cria organizações e associações a partir do `OrganizationId` legado dos usuários. `dryRun` é true por padrão, com ou sem corpo, e nesse caso nada é gravado. Devolve `200` com `{ "dryRun", "organizationsCreated", "membershipsCreated", "usersSkipped", "organizations": [ { "legacyValue", "slug", "users" } ], "truncated" }`. Veja [Backfill](organizations#backfill).

## Tokens SCIM {#scim-tokens}

### Gerar token {#generate-token}

```
POST /api/v1/scim/tokens
Content-Type: application/json

{
  "clientId": "client-id",
  "description": "Entra provisioning",
  "expiresInDays": 365
}
```

`description` e `expiresInDays` são opcionais (omita `expiresInDays` para obter um token sem expiração). Devolve o token em bruto uma única vez. Guarde-o em segurança, pois não pode ser obtido novamente.

`organizationId` é opcional e etiqueta cada usuário criado pelo token (veja [Organizações](organizations#membership-from-a-scim-token)). Deve designar uma organização existente: caso contrário o resultado é `400 unknown_organization`, e um valor malformado dá `400 invalid_request`.

`"organizationScoped": true` confina o token a essa organização: consulte [SCIM com âmbito de organização](scim#organization-scoped-scim). Sem um `organizationId`, é `400 invalid_request`.

### Listar tokens {#list-tokens}

```
GET /api/v1/scim/tokens?clientId=client-id
```

Devolve os metadados do token (ID, data de criação) sem o valor do token em bruto. Cada token mostra `organizationScoped`, `true` ou `false`.

### Revogar token {#revoke-token}

```
DELETE /api/v1/scim/tokens/{tokenId}?clientId=client-id
```

## Tokens {#tokens}

### Personificar utilizador {#impersonate-user}

```
POST /api/v1/token?clientId=client-id&userId=user-id&scopes=openid%20profile
```

Emite tokens (de acesso, de atualização e, quando `openid` é pedido, o id token) em nome de um utilizador, sem exigir as suas credenciais. Útil para testes e suporte. Os parâmetros são passados como query strings.

| Parâmetro de consulta | Obrigatório | Descrição |
|---|---|---|
| `clientId` | Sim | O cliente para o qual os tokens são emitidos. Os tempos de vida dos tokens provêm da configuração deste cliente. |
| `userId` | Sim | O utilizador a personificar. |
| `scopes` | Não | Lista de âmbitos **separados por espaços** (codifique os espaços no URL). Predefine-se para os `AllowedScopes` do cliente quando omitido. |

Restrições:

- Os âmbitos estão limitados aos `AllowedScopes` do cliente; pedir qualquer âmbito que o próprio cliente não pudesse pedir devolve `400 invalid_scope`.
- O âmbito de administração (`AdminApi:Scope`, predefinição `authagonal-admin`) **não pode** ser emitido através deste endpoint; pedi-lo devolve `403 forbidden_scope`. Isto impede que um token de administração (possivelmente com tempo limitado) emita um token de acesso/atualização de administração de longa duração.
- Um pedido cuja organização não possa ser determinada devolve `400 access_denied` ou `400 account_selection_required`.

A resposta é uma resposta de token padrão com `access_token`, `refresh_token`, `id_token` opcional, `expires_in` e o `scope` concedido (separado por espaços).
