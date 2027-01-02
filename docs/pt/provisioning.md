---
layout: default
title: Aprovisionamento
locale: pt
---

# Aprovisionamento TCC

O Authagonal aprovisiona utilizadores em aplicações a jusante através do padrão **Try-Confirm-Cancel (TCC)**. Isto garante que todas as aplicações concordam antes de um utilizador obter acesso, com uma reversão limpa se alguma aplicação o rejeitar.

## Quando é executado o aprovisionamento {#when-provisioning-runs}

O aprovisionamento é executado automaticamente sempre que um utilizador é criado, qualquer que seja a via de criação, exceto que um utilizador convidado não é aprovisionado no convite, mas na sua primeira autorização através de um cliente com `ProvisioningApps`:

| Endpoint | Acionador |
|---|---|
| `POST /api/v1/profile/` | Criação de utilizador por um administrador |
| `POST /api/auth/register` | Registo self-service |
| SAML ACS (`POST /saml/{id}/acs`) | Primeiro início de sessão SSO (novo utilizador) |
| Callback OIDC (`GET /oidc/callback`) | Primeiro início de sessão SSO (novo utilizador) |
| SCIM (`POST /scim/v2/Users`) | Aprovisionamento pelo fornecedor de identidade |
| `GET /connect/authorize` | Primeira autorização através de um cliente com `ProvisioningApps` |

As combinações aplicação/utilizador já aprovisionadas são ignoradas (o registo é feito na tabela `UserProvisions`). Uma [admissão na organização](#organization-admission) por SCIM volta a consultar todas as aplicações, e um `POST` com âmbito de organização e `active: false` cria a conta sem consultar nenhuma.

As vias de criação de utilizadores aprovisionam em **todas as aplicações configuradas**. O endpoint de autorização aprovisiona apenas nas aplicações da lista `ProvisioningApps` do cliente.

**Em caso de rejeição:** se alguma aplicação de aprovisionamento rejeitar o utilizador na fase Try, se um callback falhar ou se a transação falhar depois das confirmações, cada aplicação que possa guardar algo do utilizador é cancelada ou compensada (ver [Falha e compensação](#failure-and-compensation)) e o utilizador acabado de criar é revertido por uma única reversão partilhada pelas vias que criam utilizadores (ver [Reversão de um utilizador criado](#rollback-of-a-created-user)). O utilizador fica no Authagonal e em todas as aplicações aprovisionadas, ou em nenhuma. Isto evita utilizadores criados pela metade. O que o chamador vê depende da via:

| Via | Resposta |
|---|---|
| Criação pelo administrador (`POST /api/v1/profile/`), registo self-service | `422 Unprocessable Entity` com o motivo da rejeição |
| SAML ACS, callback OIDC | `400 Bad Request`, `{ "error": "provisioning_rejected", "message": "..." }` |
| Criação por SCIM, com âmbito de cliente | SCIM `400`, `scimType: invalidValue`, com uma mensagem fixa (o texto da aplicação a jusante não é repetido para o fornecedor de identidade) |
| SCIM, com âmbito de organização | Consulte [Admissão na organização](#organization-admission) |
| Confirmação da reivindicação de uma conta sem palavra-passe | `400 provisioning_rejected` em JSON, ou um redirecionamento para `/login?error=provisioning_rejected&error_description=...` no caso de um clique no browser (consulte [Promover um utilizador](user-upgrade)) |
| `GET /connect/authorize` | Redirecionamento de volta para o cliente com `error=access_denied` |

O pedido de criação pelo administrador aceita `skipProvisioning: true`, para um chamador próprio que é ele mesmo o destino do aprovisionamento e não quer que o seu próprio callback seja reinvocado enquanto ainda está a meio da configuração do utilizador. Nada é aprovisionado e nenhuma aplicação é chamada para esse utilizador.

## Configuração {#configuration}

### 1. Definir as aplicações de aprovisionamento
{: id="1-define-provisioning-apps"}

Em `appsettings.json`:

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

`ReceiveGroups` é opcional (predefinição `false`): a aplicação recebe também os [callbacks de grupos](#group-callbacks).

`TryTimeoutSeconds` é opcional (predefinição 60). Aplica-se por inteiro ao Try de alguém que o SCIM adiciona a uma organização ou volta a admitir nela, e a `/groups/try`; qualquer outro Try (registo, início de sessão, criação por um administrador) é abandonado ao fim de 10 segundos, no máximo, seja qual for o valor. Aumente-o quando a aplicação a jusante faz trabalho real durante esses dois. Confirm, Cancel e Deprovision usam sempre um tempo limite curto e fixo (10 segundos) que não é ajustável; devem ser sempre operações leves. Um valor igual ou inferior a zero definido na configuração impede o arranque do host, com uma mensagem que indica a definição.

A secção de configuração `ProvisioningApps` só é lida quando não está registado nenhum `IProvisioningAppStore`. Os fornecedores Azure Table, AWS e SQL registam cada um o seu, e a biblioteca passa então a resolver as aplicações a partir do armazenamento (consulte [Resolução personalizada de aplicações](#custom-app-resolution)). Com um fornecedor persistente, defina portanto as aplicações através da API de administração e não em `appsettings.json`.

### 2. Atribuir aplicações aos clientes
{: id="2-assign-apps-to-clients"}

Cada cliente declara em que aplicações os seus utilizadores têm de ser aprovisionados, através do campo `provisioningApps` do registo do cliente. Defina-o através da API de administração de clientes (a configuração de inicialização `Clients` não inclui este campo). A criação de um cliente associa o registo completo, e `PUT /api/v1/clients/{clientId}` funde os campos que enviar com o cliente guardado, pelo que um pedido que contenha apenas `provisioningApps` deixa o resto do cliente inalterado:

```
PUT /api/v1/clients/web-app
{
  "provisioningApps": ["my-backend"]
}
```

Quando um utilizador autoriza através de `web-app`, é aprovisionado em `my-backend`, caso ainda não o tenha sido.

## Protocolo TCC {#tcc-protocol}

O Authagonal faz três tipos de chamadas HTTP ao seu endpoint de aprovisionamento. Todas usam `POST` com corpos JSON e `Authorization: Bearer {ApiKey}`.

### Fase 1: Try {#phase-1-try}

**Pedido:** `POST {CallbackUrl}/try`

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

Os campos nulos (incluindo `customAttributes` quando o utilizador não tem nenhum) são omitidos do conteúdo. `organizationId` é o da própria conta e é omitido enquanto a pessoa estiver suspensa nessa organização ou tiver sido removida dela.

**Respostas esperadas:**

| Estado | Corpo | Significado |
|---|---|---|
| `200` | `{ "approved": true }` | O utilizador pode ser aprovisionado. A aplicação cria um registo **pendente**. |
| `200` | `{ "approved": false, "reason": "..." }` | O utilizador é rejeitado. Não é criado nenhum registo. |
| `2xx` | Corpo vazio | Tratado como aprovado. |
| `2xx` | Corpo impossível de interpretar | Tratado como aprovado, exceto numa [admissão na organização](#organization-admission). |
| Não 2xx | Qualquer | Tratado como falha. |

Devolva um valor `approved` explícito. Uma resposta cujo corpo não possa ser lido como JSON é aprovada, pelo que um endpoint mal configurado que responda `200` com uma página HTML aprova todos os utilizadores. Uma [admissão na organização](#organization-admission) é a exceção: aí é uma falha.

O `transactionId` identifica esta tentativa de aprovisionamento. A sua aplicação deve guardá-lo juntamente com o registo pendente.

Uma resposta de aprovação pode também devolver `organizationId`, `customAttributes` e `emailVerified`. O Authagonal funde-os no utilizador: `organizationId` só é aplicado se o utilizador ainda não tiver um (as aplicações seguintes na mesma transação veem a atribuição anterior), as entradas de `customAttributes` são fundidas chave a chave e `emailVerified: true` marca o email do utilizador como confirmado (use-o quando a aplicação a jusante já tiver verificado o endereço; o registo self-service dispensa então o email de verificação). Tanto `organizationId` como os atributos transitam para os tokens (claim `org_id`; atributos personalizados através da configuração `UserClaims` do âmbito). Os valores fundidos são guardados no utilizador depois de todas as aplicações terem confirmado. Numa [admissão na organização](#organization-admission), `organizationId` é ignorado.

Pode também devolver `alreadyExists: true` (um booleano, `false` quando ausente) para indicar que a aplicação já tinha este utilizador antes desta transação, como acontece com um trazido por uma migração, que não tem registo de aprovisionamento. Veja [Aplicações que o utilizador já tinha](#apps-the-user-already-had).

### Fase 2: Confirm {#phase-2-confirm}

Chamada apenas se **todas** as aplicações tiverem devolvido `approved: true` na fase Try.

**Pedido:** `POST {CallbackUrl}/confirm`

```json
{
  "transactionId": "a1b2c3d4..."
}
```

**Resposta esperada:** `2xx` (qualquer corpo). A sua aplicação promove o registo pendente a confirmado. Uma resposta que não seja 2xx ou um tempo limite esgotado (10 segundos) conta como confirmação falhada. Só o estado é lido, pelo que o tamanho do corpo não importa. Uma resposta de sucesso significa que a sua aplicação tem agora a conta do utilizador, independentemente do que respondeu a `/try`: veja [Aplicações que o utilizador já tinha](#apps-the-user-already-had).

### Fase 3: Cancel {#phase-3-cancel}

Chamada quando a transação falha, para limpar o que ela deixou:

- Se o Try de **alguma** aplicação for rejeitado, falhar (uma resposta superior a 1 MiB conta como falha) ou esgotar o tempo limite, **é enviado Cancel a todas as aplicações já testadas com Try**: as aplicações cujo Try teve êxito e também a aplicação cujo Try falhou, porque pode ter feito trabalho antes de a rejeição ou a falha chegar ao Authagonal (um Try que esgotou o tempo limite, em particular, pode ter terminado do lado da aplicação).
- Se a confirmação de uma aplicação falhar, é enviado Cancel à aplicação que falhou e a todas as que ainda não foram confirmadas (ver [Em caso de falha parcial da confirmação](#on-partial-confirm-failure)).

Como a aplicação que falhou também é cancelada, um Cancel pode chegar a uma aplicação que não tem nenhum registo para o `transactionId`; responda-lhe na mesma com `2xx`. Uma aplicação que já detinha o utilizador pode receber um Cancel depois do seu Confirm (consulte [Aplicações que o utilizador já tinha](#apps-the-user-already-had)).

**Pedido:** `POST {CallbackUrl}/cancel`

```json
{
  "transactionId": "a1b2c3d4..."
}
```

**Resposta esperada:** `200` (qualquer corpo). A sua aplicação elimina o registo pendente.

Um Cancel que falha é enviado mais uma vez de imediato e, se também falhar, o Authagonal regista o erro e prossegue: um Cancel nunca é repetido depois disso, porque a expiração própria que a sua aplicação aplica aos registos não confirmados o cobre. A sua aplicação deve **eliminar os registos não confirmados ao fim de um TTL** (por exemplo, 1 hora) como rede de segurança.

## Diagrama de fluxo {#flow-diagram}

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

### Em caso de falha {#on-failure}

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

### Em caso de falha parcial da confirmação {#on-partial-confirm-failure}

Se uma confirmação falhar, o Authagonal reverte toda a transação:

1. A aplicação que falhou e todas as aplicações ainda não confirmadas recebem `POST {CallbackUrl}/cancel`.
2. A aplicação que falhou e, depois, todas as que já confirmaram **nesta transação** (a mais recente primeiro) são compensadas com `DELETE {CallbackUrl}/users/{userId}` (a mesma chamada do [desaprovisionamento](#deprovisioning)). Envia-se também o DELETE à aplicação que falhou porque a sua confirmação pode ter sido aplicada antes de a falha chegar ao Authagonal (um tempo limite esgotado, uma ligação interrompida ao enviar a resposta), e o Cancel não faz nada por uma aplicação que já passou a sua confirmação. As aplicações em que o utilizador foi aprovisionado por uma transação anterior não são afetadas (ver [Aplicações que o utilizador já tinha](#apps-the-user-already-had)).
3. É gerado um erro de aprovisionamento e a via chamadora reverte o utilizador acabado de criar (ou, no caso do endpoint de autorização, responde com um erro).

Não é escrito nenhum registo de aprovisionamento para uma transação cuja confirmação falhou, pelo que uma nova tentativa volta a tentar todas as aplicações.

A mesma compensação é executada quando algo falha depois das confirmações: a escrita dos registos de aprovisionamento ou a gravação, no utilizador, dos valores que as aplicações fundiram (`organizationId`, `customAttributes`, `emailVerified`). É enviado o `DELETE` a todas as aplicações confirmadas nesta transação, e os registos de aprovisionamento que a transação escreveu são removidos.

## Falha e compensação {#failure-and-compensation}

| Onde falha | O que o Authagonal faz |
|---|---|
| Antes do primeiro Try (não é possível ler a lista de aplicações ou os registos de aprovisionamento do utilizador, ou uma aplicação não tem configuração) | Nada foi chamado, pelo que nada é cancelado. É gerado um erro de aprovisionamento e o chamador reverte. |
| Um Try é rejeitado, falha ou esgota o tempo limite | É enviado `/cancel` a todas as aplicações já testadas com Try, incluindo a que falhou. |
| Uma confirmação falha | É enviado `/cancel` à aplicação que falhou e a todas as não confirmadas; é enviado `DELETE` à aplicação que falhou e a todas as confirmadas antes dela. |
| Falha a escrita dos registos de aprovisionamento ou a gravação da fusão | É enviado `DELETE` a todas as aplicações confirmadas nesta transação. |
| Um `DELETE` de compensação não é concluído | É enviado mais uma vez de imediato; se também não for concluído, fica **em dívida** (abaixo). |

Qualquer falha dentro do aprovisionamento, incluindo uma leitura do armazenamento antes do primeiro Try, chega ao chamador como um erro de aprovisionamento, pelo que a reversão do chamador é executada. A compensação é executada mesmo que o pedido que a iniciou tenha sido abandonado: o cliente desligar não pode deixar uma conta de aplicação para trás.

### DELETE de compensação e eliminações em dívida {#compensating-deletes-and-owed-deletes}

Um `DELETE {CallbackUrl}/users/{userId}` de compensação está **concluído** quando a aplicação responde `2xx` ou `404` (não tem nenhuma conta desse utilizador, que é para o que o DELETE servia). Qualquer outra resposta, ou a falta de resposta, não conta como concluído.

Um `DELETE` que não é concluído é enviado de novo de imediato. Se também falhar, é registado como **em dívida**: um registo por utilizador e aplicação, numa tabela própria (`OwedCompensations` no Azure Table Storage, no DynamoDB e no SQL por igual) que nunca é lida como registo de aprovisionamento, pelo que uma eliminação em dívida nunca é confundida com o facto de o utilizador estar aprovisionado nessa aplicação. O registo guarda o id da transação, quando o DELETE passou a estar em dívida, o número de novas tentativas e o que a aplicação respondeu da última vez.

O repetidor de compensações em dívida envia então o `DELETE` de novo até a aplicação responder `2xx` ou `404`, e remove o registo. Este repetidor:

- envia-o pela primeira vez um minuto depois de ter passado a estar em dívida e espera o dobro do tempo após cada tentativa falhada, até uma hora; mantém-se numa hora e **nunca desiste**, registando cada tentativa e o que a aplicação respondeu;
- é executado apenas no líder do cluster (um nó autónomo é sempre o líder) e lê a tabela das eliminações em dívida de cinco em cinco minutos quando nada vence antes;
- continua a tentar numa aplicação que já não está configurada, porque a eliminação continua em dívida, desde que o anfitrião tenha pelo menos uma aplicação configurada;
- descarta sem enviar uma eliminação em dívida quando o utilizador foi entretanto aprovisionado de novo nessa aplicação (um registo de aprovisionamento mais recente do que a dívida), porque enviá-la eliminaria a conta criada pela transação posterior;
- é registado pelo `AddAuthagonal`. Um anfitrião que se compõe com `AddAuthagonalCore` e regista os seus próprios armazenamentos regista-o com `AddHostedService<OwedCompensationRetrier>()`; um anfitrião que não regista nenhum `IOwedCompensationStore` não tem como dever nada: o repetidor termina de imediato, e um DELETE compensatório que falha duas vezes é apenas registado no log como Error e descartado, pelo que a conta na aplicação fica para trás e tem de ser removida à mão. Um anfitrião assim deve registar um `IOwedCompensationStore`.

Um anfitrião sem nenhuma aplicação de aprovisionamento configurada nunca lê a tabela `OwedCompensations` e não vê nada disto. As eliminações ainda em dívida de quando tinha uma continuam guardadas e voltam a ser tratadas assim que for configurada uma aplicação. `OwedCompensations` está entre as tabelas da [cópia de segurança](backup-restore#default-tables) predefinidas.

### Aplicações que o utilizador já tinha {#apps-the-user-already-had}

Um reaprovisionamento forçado (`ReprovisionAsync`) volta a executar todas as aplicações, mesmo onde o utilizador já tem um registo de aprovisionamento. A compensação nunca envia `DELETE` a uma aplicação assim, apenas `/cancel`: um reaprovisionamento falhado não pode retirar uma conta de aplicação que o utilizador tem hoje. Por isso, `/cancel` tem também de anular o `/confirm` dessa transação. O mesmo se aplica quando outra transação registou o utilizador na aplicação enquanto esta decorria (o mesmo pedido enviado duas vezes): a aplicação recebe `/cancel` e o registo mantém-se.

De resto, o Authagonal só conhece uma conta pelo respetivo registo de aprovisionamento. Uma aplicação que tinha o utilizador sem esse registo, por exemplo uma cujas pessoas foram trazidas pela [ferramenta de migração](migration), indica-o respondendo a `/try` com `alreadyExists: true`. Nessa transação a aplicação é tratada como uma que o utilizador já tinha: recebe `/cancel` e nunca `DELETE`, nem de imediato nem como eliminação em dívida. O registo de aprovisionamento continua a ser escrito quando a transação tem êxito e removido quando falha.

Uma aplicação assim continua a dever a conta no `/confirm`. Uma resposta de sucesso ao `/confirm` significa que a aplicação tem agora a conta do utilizador, independentemente do que respondeu a `/try`: entre as duas chamadas, outro início de sessão da mesma pessoa pode ter falhado e levado à eliminação da conta. Uma aplicação que verifique que a conta desapareceu volta a criá-la, ou responde ao `/confirm` com um erro, que faz falhar a transação, de modo que o próximo início de sessão volta a perguntar.

### Reversão de um utilizador criado {#rollback-of-a-created-user}

As vias que criam um utilizador e depois o aprovisionam revertem através de **uma única reversão partilhada** quando o aprovisionamento falha:

| Chamador | Resposta |
|---|---|
| Registo self-service (`POST /api/auth/register`) | `422`, `provisioning_rejected` |
| Criação por um administrador (`POST /api/v1/profile/`) | `422`, `provisioning_rejected` |
| SAML ACS | `400`, `provisioning_rejected` |
| Callback OIDC | `400`, `provisioning_rejected` |
| Criação por SCIM (`POST /scim/v2/Users`), com âmbito de cliente | SCIM `400`, `scimType: invalidValue` |
| SCIM, com âmbito de organização | Consulte [Admissão na organização](#organization-admission) |

A reversão remove tudo o que a criação fez para esse utilizador, por esta ordem: os registos de aprovisionamento do utilizador, a entrada do índice de id externo do SCIM que a criação definiu (só uma criação por SCIM define uma) e o utilizador. Um pedido enviado de novo depois não encontra nada do primeiro e tem êxito. Cada remoção é executada por si, nunca com o token de cancelamento do pedido, pelo que um cliente que desliga não pode deixar o utilizador meio removido. Uma remoção que falha não impede as outras; depois de todas terem sido tentadas, as falhas são lançadas em conjunto, pelo que um chamador nunca comunica uma reversão que não aconteceu (a resposta da tabela não é então enviada). As eliminações em dívida não fazem parte da reversão: descrevem eliminações ainda por fazer em aplicações a jusante e sobrevivem ao utilizador.

Cada via mantém a sua própria resposta, como na tabela; só a remoção é partilhada.

## Admissão na organização {#organization-admission}

Quando o [diretório](scim#organization-scoped-scim) de uma organização torna alguém um membro `active`, ou abre a sua conta fechada, todas as aplicações de aprovisionamento são consultadas primeiro. As alterações de nome, funções ou grupos, a desativação e `DELETE` não consultam.

É uma transação como qualquer outra, com estas diferenças:

- Todas as aplicações configuradas são consultadas, também as que já detêm a pessoa.
- `organizationId` em `/try` é a organização a que a pessoa está a aderir, seja qual for a da própria conta.
- **Aprove um `/try` para alguém que já conta nessa organização, sem ocupar um segundo lugar.**
- **`/cancel` tem de anular o `/confirm` dessa transação, além do seu `/try`.** A uma aplicação que já detinha a pessoa nunca é enviado `DELETE` (consulte [Aplicações que o utilizador já tinha](#apps-the-user-already-had)).
- Uma resposta `2xx` com um corpo que não pode ser lido é uma falha, não uma aprovação. Um corpo vazio aprova.
- `organizationId` na resposta é ignorado. `customAttributes` e `emailVerified` são fundidos, e retirados de novo se a admissão falhar.
- A associação é gravada depois de todas as aplicações terem confirmado. Se essa gravação falhar, as aplicações são compensadas como numa confirmação falhada.

| Resultado | Resposta SCIM |
|---|---|
| Uma aplicação responde `"approved": false` | `400 invalidValue`, com o `reason` da aplicação |
| Qualquer outra falha | `503`; o pedido pode ser enviado de novo |

Em ambos os casos ninguém é admitido, e uma conta criada para o pedido é removida.

**O seu próprio orquestrador.** `IProvisioningOrchestrator.ProvisionOrganizationMemberAsync(user, organizationId, commit, ct)` tem uma implementação predefinida que executa `ReprovisionAsync` e depois `commit`. Uma implementação existente continua a compilar, mas as suas aplicações não são informadas da organização e mantêm o seu lugar quando `commit` falha. Substitua-a se alguma aplicação conta lugares. Execute `commit` apenas depois de todas as aplicações terem concordado. Para um `400` com o motivo da aplicação, lance uma `ProvisioningException` com `Refused = true`; qualquer outra falha é um `503`.

## Callbacks de grupos {#group-callbacks}

Uma aplicação com `ReceiveGroups` é consultada sobre cada alteração que um diretório faz aos [grupos SCIM](scim#groups) de uma organização, e pode recusá-la. Os grupos de tokens com âmbito de cliente não são enviados. As chamadas são `POST {CallbackUrl}/groups/try`, depois `/groups/confirm` ou `/groups/cancel`, com `Authorization: Bearer {ApiKey}`.

Uma ferramenta de design que dá a cada membro de `Design team` um lugar num conjunto de licenças recebe isto em `/groups/try`:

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

`change` é `upsert` ou `delete`. `externalId` é omitido quando o grupo não tem nenhum. Uma eliminação lista os membros do grupo em `removeMembers`. `/groups/confirm` tem o mesmo corpo, com os membros tal como foram gravados. `/groups/cancel` tem:

```json
{ "transactionId": "a1b2c3d4...", "organizationId": "org_acme" }
```

Respostas a `/groups/try`:

| Estado | Corpo | Significado |
|---|---|---|
| `2xx` | Vazio, ou `{ "approved": true }` | Aceite. |
| `2xx` | `{ "approved": false, "reason": "..." }` | A alteração é recusada. |
| `2xx` | `{ "refusedMembers": [{ "userId": "user-id-2", "reason": "No place left" }] }` | Aceite, exceto para estas pessoas. |
| `2xx` | Um corpo que não pode ser lido | Falha. |
| Não 2xx | Qualquer | Falha. |

- A ordem é: o `/groups/try` de todas as aplicações, depois o grupo é gravado, depois o `/groups/confirm` de todas as aplicações.
- Uma recusa é `400 invalidValue` para o diretório, com o `reason`. Às aplicações que tinham concordado é enviado `/groups/cancel`.
- `refusedMembers` só conta para pessoas em `addMembers` ou `removeMembers`. Em `PATCH`, o resto da alteração é feito e a resposta é depois `400`. Em `POST`, `PUT` e `DELETE`, toda a alteração é recusada.
- Numa falha, o grupo fica como estava e a resposta é `503`; o diretório envia o pedido de novo. `/groups/cancel` tem de anular o `/groups/try` ou o `/groups/confirm` dessa transação.
- Se o grupo mudar enquanto as aplicações são consultadas, de modo que a alteração vá além do que aprovaram, são consultadas de novo com um novo `transactionId`. Após três rondas, a resposta é `503`.
- `/groups/try` espera `TryTimeoutSeconds`; Confirm e Cancel esperam 10 segundos. Um Cancel falhado é enviado mais uma vez, pelo que deve ser a sua aplicação a expirar os registos não confirmados.

Uma pessoa que sai da organização ou é suspensa não é enviada aqui. Os [eventos de organização](organizations#organization-events) `organization.member.removed` e `organization.member.suspended` são o único aviso.

## Resolução personalizada de aplicações {#custom-app-resolution}

A biblioteca escolhe por si a origem das aplicações:

- Quando está registado um `IProvisioningAppStore`, o que acontece com todos os fornecedores Azure Table, AWS e SQL, as aplicações vêm do armazenamento (`StoreProvisioningAppProvider`) e são geridas através da API de administração abaixo.
- Caso contrário, são lidas da secção de configuração `ProvisioningApps` (`ConfigProvisioningAppProvider`).

Registe o seu próprio `IProvisioningAppProvider` antes de `AddAuthagonal` para resolver as aplicações de outra forma, por exemplo por inquilino; a predefinição da biblioteca só é adicionada se não estiver registado nenhum:

```csharp
builder.Services.AddSingleton<IProvisioningAppProvider, MyAppProvider>();
builder.Services.AddAuthagonal(builder.Configuration);
```

O fornecedor devolve uma lista de aplicações e os respetivos URLs de callback. O `TccProvisioningOrchestrator` chama Try/Confirm/Cancel em cada uma.

> **Por predefinição, `CallbackUrl` tem de ser publicamente encaminhável.** O Authagonal valida-o quando é escrito e de novo em cada pedido que faz, recusando destinos de loopback, RFC1918, link-local e `.internal`/`.local` (um callback de aprovisionamento é um URL obtido pelo servidor). Uma aplicação de aprovisionamento que corra dentro da sua própria rede é uma implementação suportada: indique-a em [`Auth:AllowedInternalTargets`](configuration#outbound-fetches-ssrf-guard).

### API de administração {#admin-api}

As aplicações guardadas no armazenamento são geridas em `/api/v1/provisioning/apps` (política `IdentityAdmin`; todas as alterações são auditadas):

| Rota | Comportamento |
|---|---|
| `GET /` | `{ "apps": [{ "appId", "name", "callbackUrl", "hasApiKey", "tryTimeoutSeconds", "receiveGroups" }], "limit": n }`. A chave de API nunca é devolvida, apenas `hasApiKey`. `limit` é a quota de aplicações, nula quando não existe. |
| `POST /` | Criar. `name` e `callbackUrl` são obrigatórios; `apiKey`, `tryTimeoutSeconds` e `receiveGroups` (predefinição `false`) são opcionais. É gerado um `appId` de 12 caracteres. Acima da quota, `400 provisioning_app_limit`. |
| `PUT /{appId}` | Substitui `name`, `callbackUrl` e `tryTimeoutSeconds` (`name` e `callbackUrl` voltam a ser obrigatórios). `apiKey` omitido ou nulo deixa a chave inalterada; uma string vazia apaga-a. `receiveGroups` omitido deixa-o inalterado. `404 app_not_found` para uma aplicação desconhecida. |
| `DELETE /{appId}` | `{ "removed": true }`. |
| `POST /{appId}/test` | Envia à aplicação um Try com um utilizador de teste fixo (`test-user`, `test@example.com`), com um tempo limite de 10 segundos. Devolve `{ "success", "statusCode", "body" }` (o corpo é truncado a 1000 caracteres). As falhas de ligação devolvem `success: false, statusCode: 0` em vez de um estado de erro. |

`callbackUrl` tem de ser um URL `http` ou `https` absoluto num anfitrião externo, conforme descrito acima. `tryTimeoutSeconds` é limitado ao intervalo de 5 a 300 segundos. O `appId` é o que um cliente indica em `provisioningApps`.

## Desaprovisionamento {#deprovisioning}

Quando um utilizador é eliminado através da API de administração (`DELETE /api/v1/profile/{userId}`) ou desaprovisionado através de SCIM por um token com âmbito de cliente (`DELETE /scim/v2/Users/{id}`, uma eliminação lógica que desativa o utilizador), o Authagonal chama `DELETE {CallbackUrl}/users/{userId}` em cada aplicação em que o utilizador foi aprovisionado, com um tempo limite de 10 segundos, e remove o registo de aprovisionamento. Isto é feito na medida do possível: as falhas são registadas mas não bloqueiam a eliminação. Uma aplicação que já não esteja configurada é ignorada com um aviso.

Um `DELETE` SCIM [com âmbito de organização](scim#organization-scoped-scim) não chama nenhuma aplicação: termina uma associação, e o evento de organização `organization.member.removed` assinala-o.

`ReprovisionAsync` em `IProvisioningOrchestrator` volta a executar Try e Confirm para todas as aplicações, mesmo quando o utilizador já está aprovisionado. A biblioteca usa-o quando uma conta sem palavra-passe é reivindicada (consulte [Promover um utilizador](user-upgrade)); um simples novo início de sessão nunca o faz.

## Implementar os endpoints a montante {#implementing-the-upstream-endpoints}

### Exemplo mínimo (Node.js/Express) {#minimal-example-nodejsexpress}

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
