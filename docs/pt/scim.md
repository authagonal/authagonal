---
layout: default
title: Aprovisionamento SCIM 2.0
nav_order: 13
locale: pt
---

# Aprovisionamento SCIM 2.0

A Authagonal suporta o SCIM 2.0 (System for Cross-domain Identity Management) para o aprovisionamento automatizado de utilizadores a partir de fornecedores de identidade empresariais como o Microsoft Entra ID, o Okta e o OneLogin.

## Descrição geral {#overview}

O SCIM é um protocolo de aprovisionamento de entrada: o seu fornecedor de identidade envia para a Authagonal as alterações de utilizadores e grupos. Complementa o aprovisionamento de saída TCC (Try-Confirm-Cancel) já existente, que envia utilizadores para aplicações a jusante.

**Operações suportadas:**
- CRUD de utilizadores (criar, ler, atualizar e eliminar: desativação lógica, ou remoção da organização no [âmbito de organização](#organization-scoped-scim))
- CRUD de grupos com gestão de membros
- Filtragem (operadores `eq` e `co` sobre `userName`, `externalId`, `displayName`)
- Paginação: baseada em cursor (`cursor`/`nextCursor`) tanto em utilizadores como em grupos; `startIndex` continua a ser aceite em grupos, e em utilizadores com âmbito de organização, mas não é anunciado
- PATCH para atualizações parciais (incluindo a desativação com `active=false`)
- Mapeamento de grupos para funções resolvido na emissão de tokens

**Não suportado:** operações em massa, ordenação, ETags, gestão de palavras-passe através de SCIM.

Um token está circunscrito ao seu cliente SCIM: um utilizador ou grupo criado por um cliente é invisível (404) para todos os outros. Uma credencial [com âmbito de organização](#organization-scoped-scim) está, em vez disso, circunscrita a uma organização.

## Gerar um token SCIM {#generating-a-scim-token}

Os endpoints SCIM são autenticados com Bearer tokens estáticos, ou com o token de um [emissor externo](#external-issuers). Gere tokens através da API de administração:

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

A resposta inclui o token em bruto **uma única vez**. É guardado como hash SHA-256 e não pode ser recuperado mais tarde, por isso guarde-o em segurança:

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

Omita `expiresInDays` (ou passe `0`) para obter um token sem expiração.

### Etiquetar os utilizadores de um conector com uma organização {#tagging-a-connectors-users-with-an-organization}

`organizationId` é opcional. Quando está definido, todos os utilizadores aprovisionados através desse token são gravados com esse
`OrganizationId`, que é emitido como a claim `org_id` nos respetivos tokens. O SCIM não oferece a um conector nenhuma forma
de indicar qual dos seus clientes está a sincronizar: o SCIM core não define nenhum atributo de organização e a
extensão enterprise não está implementada (consulte *Suporte de esquemas* abaixo). Vinculá-la à credencial
responde a essa pergunta sem precisar de um cliente OAuth por cliente.

Se o omitir, os utilizadores ficam sem etiqueta, que é como todos os tokens se comportavam antes de isto existir. Nada é alguma vez
derivado do id do cliente.

Duas regras:

- **Apenas na criação.** Uma sincronização posterior através de um token com outra etiqueta não volta a etiquetar uma conta ativa.
- **Precede o aprovisionamento.** Uma resposta TCC `/try` só preenche uma organização que ainda esteja vazia
  (consulte [Aprovisionamento](provisioning.md)), pelo que uma vinculação explícita à credencial prevalece, e o payload de `/try`
  transporta o valor vinculado para que uma aplicação a jusante possa ver de que cliente veio a sincronização.

Quando `organizationId` identifica uma [organização](organizations) existente, a criação também grava uma associação `active` a essa organização (sem funções) e audita `scim.organization_member_added`, para que não seja depois recusado um token ao utilizador pela verificação de associação da organização. Um id que não identifique nenhuma organização fica apenas como etiqueta `org_id`, que é o que fazem os tokens emitidos antes de as organizações existirem. Tal como a etiqueta, a associação só é gravada na criação.

> **Etiquetar não é isolar.** A propriedade é aplicada por **cliente**, não por token. Dois tokens emitidos
> para o mesmo cliente são uma identidade com dois segredos, e cada um pode ler, renomear, desativar e
> eliminar o que o outro criou. Isso não é problema quando uma única parte os detém a todos. Se conectores
> que não confiam uns nos outros detiverem cada um o seu, atribua um cliente a cada um e mantenha os tokens com âmbito de cliente.
> Os tokens com [âmbito de organização](#organization-scoped-scim) só isolam conectores quando pertencem a organizações
> diferentes: dois da mesma organização partilham todos os membros e grupos, seja qual for o cliente para o qual cada um foi emitido.

### Delimitar as identidades que um conector pode criar {#bounding-which-identities-a-connector-may-create}

`allowedEmailDomains` é o único controlo sobre **quais** utilizadores uma credencial SCIM pode aprovisionar. Defina-o.

Omiti-lo produz um token sem restrições, e sem restrições é mais abrangente do que parece. Um utilizador que um token com âmbito de cliente cria é
gravado com `EmailConfirmed = true` (o endereço é tratado como comprovado a partir desse momento), pelo que um
conector sem restrições pode criar `ceo@some-other-company.example` como conta pré-verificada. Quando o verdadeiro
titular iniciar sessão mais tarde através de federação, um registo sem inícios de sessão externos existentes é adotado em vez de
recusado, pelo que o seu início de sessão fica vinculado a essa conta; e como `ScimProvisionedByClientId` continua a identificar o
conector que a criou, esse conector mantém a propriedade total do objeto: pode ler o perfil, renomear
o `userName`, desativá-lo (o que revoga todas as concessões) ou eliminá-lo, o que apaga as chaves de acesso e as
associações a grupos do utilizador e marca a linha com um tombstone, de modo que o conector legítimo desse domínio recebe 404 em todas as
operações.

Um token que omita o campo regista um aviso no momento da emissão, identificando o id do token.

Indique domínios simples (`acme.example`, não `@acme.example` e não um endereço). Um valor que nunca poderia corresponder é
recusado em vez de guardado, porque um limite que não permite nada parece idêntico a um conector mal configurado.

Os operadores também podem definir um limite na configuração:

```json
{
  "Scim": {
    "Clients": {
      "your-client-id": { "AllowedEmailDomains": ["acme.example"] }
    }
  }
}
```

Os dois são **intersetados**, e uma lista vazia de qualquer das origens significa "nenhum limite desta origem". Assim, ambas
vazias significa sem restrições; qualquer uma delas sozinha aplica-se por si; e quando ambas estão definidas, só são
permitidos os domínios presentes em ambas: emitir um token pode restringir o limite configurado por um operador, mas nunca alargá-lo.
Se ambas estiverem definidas e não tiverem nenhum domínio em comum, o token não permite nenhum endereço, e a emissão de um token assim é recusada
com `400 invalid_request`. (Depois de o limite configurado mudar, um token emitido antes só é recusado para qualquer endereço se tiver um limite próprio que não partilhe nenhum domínio com o novo; caso contrário continua a funcionar, para os domínios que ambos os limites permitem ou, se apenas um dos dois estiver definido, para esse.)

É aplicado tanto na criação como em `PUT` e `PATCH`, pelo que uma mudança de nome não consegue mover uma conta para um domínio que a credencial
não tenha permissão para aprovisionar.

### Listar tokens {#listing-tokens}

```http
GET /api/v1/scim/tokens?clientId=your-client-id
Authorization: Bearer {admin-token}
```

### Revogar um token {#revoking-a-token}

```http
DELETE /api/v1/scim/tokens/{tokenId}?clientId=your-client-id
Authorization: Bearer {admin-token}
```

## Configurar o seu fornecedor de identidade {#configuring-your-identity-provider}

### URL do inquilino {#tenant-url}

```
https://your-authagonal-instance/scim/v2
```

### Autenticação {#authentication}

Utilize **OAuth Bearer Token** com o token gerado acima, ou aceite o token do próprio fornecedor de identidade ([Emissores externos](#external-issuers)).

### Microsoft Entra ID {#microsoft-entra-id}

1. No portal do Azure, aceda a **Enterprise Applications** > a sua aplicação > **Provisioning**
2. Defina Provisioning Mode como **Automatic**
3. Introduza Tenant URL: `https://your-instance/scim/v2`
4. Introduza Secret Token: o token em bruto do passo de geração
5. Clique em **Test Connection** para verificar
6. Configure os mapeamentos de atributos (ver abaixo)

### Okta {#okta}

1. Na consola de administração do Okta, aceda a **Applications** > a sua aplicação > **Provisioning**
2. Ative **SCIM connector**
3. Defina Base URL: `https://your-instance/scim/v2`
4. Defina Authentication Mode: **HTTP Header**
5. Introduza o Bearer token

### OneLogin {#onelogin}

1. Na administração do OneLogin, aceda a **Applications** > a sua aplicação > **Provisioning**
2. Ative o aprovisionamento
3. Defina SCIM Base URL: `https://your-instance/scim/v2`
4. Defina SCIM Bearer Token

## Endpoints SCIM {#scim-endpoints}

| Método | Caminho | Descrição |
|--------|------|-------------|
| GET | `/scim/v2/Users` | Listar/filtrar utilizadores |
| GET | `/scim/v2/Users/{id}` | Obter um utilizador |
| POST | `/scim/v2/Users` | Criar um utilizador |
| PUT | `/scim/v2/Users/{id}` | Substituir um utilizador |
| PATCH | `/scim/v2/Users/{id}` | Atualização parcial |
| DELETE | `/scim/v2/Users/{id}` | Tombstone (desativa; um GET posterior devolve 404). No âmbito de organização, remove o membro |
| GET | `/scim/v2/Groups` | Listar/filtrar grupos |
| GET | `/scim/v2/Groups/{id}` | Obter um grupo |
| POST | `/scim/v2/Groups` | Criar um grupo |
| PUT | `/scim/v2/Groups/{id}` | Substituir um grupo |
| PATCH | `/scim/v2/Groups/{id}` | Adicionar/remover membros |
| DELETE | `/scim/v2/Groups/{id}` | Eliminar um grupo |
| GET | `/scim/v2/ServiceProviderConfig` | Capacidades |
| GET | `/scim/v2/Schemas` | Definições de esquemas |
| GET | `/scim/v2/ResourceTypes` | Tipos de recursos |

Todos os endpoints estão também mapeados sem o segmento `/v2` (por exemplo, `/scim/Users`) para os fornecedores de identidade que acrescentam o seu próprio caminho. Os endpoints de descoberta (`ServiceProviderConfig`, `Schemas`, `ResourceTypes` e os URLs base simples `/scim/` e `/scim/v2/`, que devolvem o ServiceProviderConfig) são anónimos; tudo o resto exige um Bearer token SCIM.

Os endpoints de utilizadores e de grupos têm um limite de 200 pedidos por minuto por cliente SCIM, ou por organização no âmbito de organização; os pedidos excedentes recebem um erro SCIM com o estado `429`.

## Mapeamento de atributos {#attribute-mapping}

### Atributos de utilizador {#user-attributes}

| Atributo SCIM | Campo da Authagonal |
|---------------|------------------|
| `userName` | `Email` |
| `name.givenName` | `FirstName` |
| `name.familyName` | `LastName` |
| `displayName` | `FirstName LastName` |
| `emails[type eq "work"].value` | `Email` |
| `active` | `IsActive` |
| `externalId` | `ExternalId` |
| `preferredLanguage` (recorrendo a `locale` na sua falta) | `Locale` |

### Atributos de grupo {#group-attributes}

| Atributo SCIM | Campo da Authagonal |
|---------------|------------------|
| `displayName` | `DisplayName` |
| `externalId` | `ExternalId` |
| `members` | `MemberUserIds` |

### Suporte de esquemas {#schema-support}

Apenas `User` e `Group` do SCIM 2.0 core (RFC 7643). As tabelas acima são o conjunto suportado completo.

A **extensão enterprise de utilizador não está implementada**, pelo que `employeeNumber`, `costCenter`, `organization`,
`division`, `department` e `manager` são aceites e ignorados em vez de guardados, tanto na criação como na substituição e no
PATCH. O Entra e o Okta mapeiam vários destes atributos nos seus mapeamentos de atributos predefinidos, pelo que um conector de origem
não precisa de os remover. (Antes da 0.27.0, um PATCH que transportasse um deles era rejeitado POR INTEIRO com
`400 invalidPath`, o que fazia falhar todas as sincronizações incrementais enquanto as criações eram bem-sucedidas, e podia deixar um
desaprovisionamento `active: false` bloqueado por causa de um atributo sem relação.)

O relaxamento é restrito: um caminho CORE mal escrito como `name.givenNam` continua a responder `400` a um token com âmbito de cliente, e os
atributos só de leitura (`id`, `meta`, `groups`) mantêm a sua recusa por `mutability`.

Uma operação PATCH sem `path` aplica todos os atributos acima que o seu `value` nomeie, incluindo `emails` (quando não é indicado `userName`), `displayName` (quando não é indicado nem `name.givenName` nem `name.familyName`) e nomes escritos como `name.givenName`. Um atributo num valor assim que o servidor não conheça, incluindo um mal escrito, é ignorado: o resto do valor é aplicado e a resposta é `200`. A um atributo core mal escrito ou desconhecido nomeado num `path` é antes respondido `400 invalidPath`, exceto num utilizador sob um token com âmbito de organização, que também aí o ignora. Num `add` sem `path`, uma entrada de `emails` só altera o endereço da conta se for principal, do tipo `work` ou sem tipo; outro endereço deixa-o como está. Um valor de `emails` que não nomeie nenhum endereço (um texto ou uma matriz vazios, ou entradas cujo `value` esteja em falta, seja `null` ou esteja vazio) deixa o endereço como está, e o resto da operação é aplicado. Um atributo de texto (`userName`, `externalId`, as partes do nome, `displayName`, `preferredLanguage`, `locale`) com um valor que não seja texto, um `emails` que não seja nem texto nem uma matriz, uma entrada de `emails` que não seja um objeto, e uma entrada de `emails` com um `value` de outro tipo são recusados com 400 `invalidValue`, com ou sem `path`. Com `null` é diferente: para `emails` ou um atributo de texto é ignorado numa operação sem `path`, e recusado com 400 quando um `path` nomeia o atributo. `active` com o valor `null` é recusado com 400 em ambos os casos. Os `members` de um grupo só são alterados por uma operação cujo `path` os nomeie, e aí uma entrada que não seja um objeto é recusada com 400 `invalidValue`.

Note que o atributo enterprise `organization` **não** se torna o `org_id` do utilizador. Esse valor é
afirmado pelo próprio fornecedor de identidade do cliente, ao passo que a vinculação à credencial descrita acima é definida pelo
operador; utilize antes `organizationId` no token.

## Detalhes de comportamento {#behavior-details}

A criação e a desativação de utilizadores aqui descritas são as de um token com âmbito de cliente. Para o outro tipo, consulte [SCIM com âmbito de organização](#organization-scoped-scim).

### Criação de utilizadores {#user-creation}
- Os utilizadores aprovisionados por SCIM são criados com `EmailConfirmed = true` (apenas SSO, sem palavra-passe).
- O campo `ScimProvisionedByClientId` regista qual o cliente SCIM que criou o utilizador.
- Se o cliente tiver `ProvisioningApps` configurado, o aprovisionamento TCC é desencadeado automaticamente. Se o aprovisionamento rejeitar o utilizador, a criação SCIM é revertida e a resposta é um `400` SCIM com `scimType: invalidValue` e uma mensagem fixa (o texto da própria aplicação a jusante não é deliberadamente reenviado ao cliente SCIM).
- Criar um utilizador cujo `userName` ou `externalId` já exista devolve um conflito SCIM `409`. As alterações de email através de PUT ou PATCH são verificadas quanto a conflitos da mesma forma. Um endereço alterado também tem de ser [comprovado](#a-change-of-address) antes de a conta voltar a abrir.
- O índice de `externalId` é escrito depois da conta. Um pedido interrompido entre os dois é concluído reenviando-o: um `PUT` ou `PATCH` como habitualmente, e um `POST` embora continue a responder `409` no `userName`. Se outra conta ficar com o `externalId` entre a verificação e essa escrita, a resposta é `409` e a conta é reposta como estava, antes de qualquer grant ser revogado, hook executado ou entrada de auditoria escrita. Um pedido que não altera o `externalId` não é recusado por causa dele: se a sua linha do índice se perdeu e outra conta a toma nesse momento, o pedido é executado e o índice fica com a outra conta. Um `PUT` ou `PATCH` que deixa a conta desativada revoga os seus grants, mesmo que já estivesse desativada. Um `GET` filtrado por `externalId eq` só responde quando esse índice e a conta coincidem. Se algo que não o SCIM alterou o `externalId` da conta (uma nova execução da migração, por exemplo), não encontra nada, nem pelo valor antigo nem pelo novo, até que um `PUT` que envie o novo valor, ou qualquer `PATCH`, escreva o índice.

### Desativação de utilizadores {#user-deactivation}
- `DELETE /scim/v2/Users/{id}` marca o recurso com um **tombstone**: desativa o utilizador, mantém o registo local e preenche `ScimDeletedAt`. Um `GET /scim/v2/Users/{id}` subsequente devolve **404**, como exige a §3.6 da RFC 7644 ("the service provider MUST return a 404 for all operations associated with the previously deleted resource"). Não confirme um desaprovisionamento lendo o recurso de volta e esperando `active: false`. A leitura devolve 404, e isso é sucesso.
- O registo é mantido em vez de apagado para que uma recontratação possa ser recriada: o tombstone liberta o `userName`/`externalId` de que um novo recurso precisa, enquanto a conta local, o seu histórico de auditoria e as suas associações a grupos sobrevivem.
- `PATCH` com `active = false` também desativa o utilizador.
- Os utilizadores desativados não conseguem iniciar sessão através de palavra-passe, SAML ou OIDC.
- Todas as concessões (tokens de atualização, sessões) são revogadas na desativação.
- O desaprovisionamento das aplicações a jusante só é desencadeado por `DELETE`; uma desativação por `PATCH` revoga as concessões, mas deixa as aplicações a jusante intactas.
- Eliminar a própria conta (API de administração, purga) remove as linhas do índice de `externalId` ligadas a ela, para que o `externalId` possa ser usado de novo.

### Filtragem {#filtering}
A gramática de filtros completa da §3.4.2.2 da RFC 7644 é suportada.

**Operadores:** `eq`, `ne`, `co`, `sw`, `ew`, `gt`, `ge`, `lt`, `le` e `pr` (presença).
**Lógicos:** `and`, `or`, `not (...)`, com agrupamento por parênteses. `and` tem precedência sobre `or`.
**Caminhos:** subatributos (`name.givenName`), atributos multivalor (`emails.value`), caminhos de valor (`emails[type eq "work"].value`) e nomes com prefixo URN (`urn:ietf:params:scim:schemas:core:2.0:User:userName`).

```
userName eq "user@example.com"
userName sw "sales-" and active eq true
emails[type eq "work"].value co "@acme.com"
not (title pr)
meta.lastModified gt "2026-01-01T00:00:00Z"
```

A semântica segue a RFC: a comparação de cadeias não distingue maiúsculas de minúsculas, um atributo multivalor corresponde quando qualquer elemento corresponde, e um atributo ausente torna falsa toda a comparação exceto `ne`. Uma entrada que não seja um filtro SCIM válido é rejeitada com `400` e `scimType: invalidFilter`, indicando o problema.

**Desempenho.** `userName eq` e `externalId eq` (as pesquisas que o Entra e o Okta emitem antes de cada criação ou atualização) são resolvidos através de pesquisas pontuais indexadas em vez de uma varredura da listagem, pelo que se mantêm rápidos com qualquer número de utilizadores. Todos os outros filtros são avaliados durante a paginação pelos utilizadores do cliente, de forma limitada: as PII dos utilizadores estão encriptadas em repouso e só são pesquisáveis através de índices cegos, pelo que predicados mais ricos não podem ser delegados no armazenamento. Com paginação por cursor, `totalResults` é **omitido** enquanto `nextCursor` estiver presente e é o total exato quando `nextCursor` estiver ausente. Consulte Paginação.

### Paginação {#pagination}
As listagens de utilizadores utilizam **paginação por cursor**. Cada página de `GET /scim/v2/Users` devolve uma propriedade `nextCursor` na resposta da lista; passe-a de volta como `?cursor=` para obter a página seguinte. Quando `nextCursor` está ausente, a listagem está completa. O tamanho da página é controlado por `count` (predefinição 100, máximo 200).

Para um token com âmbito de cliente, pedir um `startIndex` superior a 1 no endpoint Users devolve um erro `400` que o encaminha para a paginação por cursor; não é oferecida paginação por deslocamento para além da primeira página. `totalResults` é **totalmente omitido** enquanto `nextCursor` estiver presente e só indica o total exato na última página. Deliberadamente, não indica o tamanho da página devolvida: um cliente de sincronização que lia `totalResults`, verificava que era igual ao número de recursos que acabara de receber e concluía que tinha o diretório inteiro lia o inquilino de forma incompleta sem dar por isso. Conduza o ciclo a partir de `nextCursor`, nunca de `totalResults`, e trate um `totalResults` ausente como "ainda não conhecido", não como zero.

**As listagens de grupos também são paginadas por cursor.** `GET /scim/v2/Groups` devolve um `nextCursor` tanto na forma filtrada
como na não filtrada; siga-o da mesma forma. `startIndex` continua a ser aceite em Groups para os clientes que já o
utilizam, mas **não é anunciado** em `ServiceProviderConfig` e não se deve confiar nele: `pagination.index` é uma
afirmação sobre o fornecedor, não sobre uma coleção, e `/Users` não o suporta, pelo que o único valor que é
verdadeiro em todo o lado é `false`. Utilize cursores, que funcionam em ambos.

Uma listagem de grupos filtrada percorre janelas limitadas em vez de materializar o inquilino inteiro, pelo que pode devolver
uma página vazia quando ainda existem correspondências mais à frente. Quando isso acontece, devolve um `nextCursor` e **omite**
`totalResults`: uma página vazia com cursor significa "continue", e uma página vazia sem cursor significa que o
conjunto filtrado está realmente vazio. Não trate a primeira página vazia como o fim da coleção.

`count=0` devolve `totalResults` sem recursos (§3.4.2.4 da RFC 7644) em ambas as coleções, e um `count`
negativo é recusado com um `400` em vez de ajustado ao limite.

### Associação a grupos através de PATCH {#group-membership-via-patch}
`PATCH /scim/v2/Groups/{id}` aceita os formatos de associação que os principais fornecedores de identidade efetivamente enviam:

- **Adicionar membros:** `op: "add"` com `path: "members"` e uma matriz de valores com objetos `{ "value": "user-id" }`. Os duplicados são ignorados.
- **Substituir membros:** `op: "replace"` com `path: "members"` substitui toda a associação pela matriz fornecida.
- **Remover um membro específico (matriz de valores):** `op: "remove"` com `path: "members"` e uma matriz de valores com os ids dos membros a remover (o formato que o Entra ID envia).
- **Remover um membro específico (filtro no caminho):** `op: "remove"` com `path: 'members[value eq "user-id"]'`, com o id transportado no filtro do caminho e sem valor (o formato que o Okta envia no desaprovisionamento).
- **Remover todos os membros:** `op: "remove"` com `path: "members"` e sem valor esvazia o grupo.

Um valor de `members` que não seja um array é recusado com `400 invalidValue`.

Um `PUT` ou `PATCH` de um grupo eliminado enquanto o pedido é aplicado responde `404` e não traz o grupo de volta.

### Mapeamento de grupos para funções {#group-to-role-mapping}
A associação a um grupo SCIM pode conceder funções da aplicação. Os mapeamentos são uma linha por par (grupo, função), e um grupo pode conceder várias funções. São resolvidos na **emissão de tokens**: as funções efetivas de um utilizador são as funções que lhe foram atribuídas diretamente mais as funções de todos os grupos mapeados a que pertence, pelo que adicionar ou remover um membro de um grupo produz efeito no token seguinte sem alterar o registo do utilizador. Um armazenamento de mapeamentos vazio não tem qualquer efeito.

Os mapeamentos são persistidos através de `IScimGroupRoleMappingStore` (implementado pelos fornecedores de armazenamento Azure e AWS; caso contrário, é registada uma implementação predefinida em memória) e são geridos pela superfície de administração da aplicação anfitriã, não através da própria API SCIM.

Opcionalmente, um cliente com `IncludeGroupsInTokens` ativado também recebe os nomes de apresentação dos grupos SCIM do utilizador como claim `groups` nos tokens emitidos.

## SCIM com âmbito de organização {#organization-scoped-scim}

Uma credencial com âmbito de organização aprovisiona uma única [organização](organizations). Os seus utilizadores são os membros dessa organização, e os seus grupos pertencem-lhe. No resto desta página, onde os dois tipos diferem, o texto descreve um token com âmbito de cliente.

### Âmbito {#scope}

| Credencial | Como é criada | Confinada a |
|---|---|---|
| Um token da biblioteca que é `organizationScoped` | `POST /api/v1/scim/tokens` | o seu `organizationId` |
| Um token de um [emissor externo](#external-issuers) | o fornecedor de identidade assina-o | a organização que detém o seu inquilino |

```json
{ "clientId": "your-client-id", "organizationId": "org_acme", "organizationScoped": true }
```

- `organizationScoped` sem um `organizationId` é `400 invalid_request`. Um `organizationId` que não identifica nenhuma organização é `400 unknown_organization`.
- Um token apenas com um `organizationId` **não** tem âmbito. [Etiqueta](#tagging-a-connectors-users-with-an-organization) o que cria e a propriedade continua a ser por cliente. Um token criado antes de `organizationScoped` existir não tem âmbito.
- Cada token listado mostra `organizationScoped`.
- O valor de um token com âmbito de organização começa por `authagonal_org_`, e um nó na v0.32.0 ou anterior responde-lhe `401`.

As duas credenciais veem os mesmos membros e os mesmos grupos da sua organização, e nada de qualquer outra. Um token com âmbito de cliente nunca vê uma conta ou um grupo que um token com âmbito de organização tenha criado.

Um token da biblioteca com âmbito continua a ter o seu `clientId`, pelo que os seus `allowedEmailDomains` e `Scim:Clients:{clientId}:AllowedEmailDomains` continuam a delimitar `userName` e `email`: um `POST` fora deles é `400`, e um `PUT` ou `PATCH` não move um endereço para fora deles. O token de um emissor externo não tem esse limite.

| Estado | Quando |
|---|---|
| `401` | o token é desconhecido, foi revogado ou expirou; o seu cliente não existe ou está desativado; a sua organização já não existe; um token externo falha uma verificação, ou nenhuma organização detém o seu inquilino |
| `403` | a organização está desativada |
| `429` | mais de 200 pedidos num minuto para uma organização, somando todas as suas credenciais |
| `503` | não é possível ler as chaves do emissor ou um armazenamento; `Retry-After: 30` |

### Emissores externos {#external-issuers}

Um fornecedor de identidade pode enviar o seu próprio token de acesso em vez de um token da biblioteca. Liste os emissores que aceita em `Scim:ExternalIssuers`. Este exemplo aceita os tokens v1 do Microsoft Entra:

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

Retire os valores de `Audiences` e `appid` de um token que o seu diretório envie.

| Chave | Significado |
|---|---|
| `Name` | Obrigatório, único sem distinguir maiúsculas de minúsculas. As definições de uma organização identificam o emissor por ele. |
| `MetadataAddress` | Obrigatório. O endereço `https` do documento de metadados OpenID que indica as chaves de assinatura. |
| `Issuer` | Obrigatório. O `iss` esperado, com `{tenantid}` exatamente uma vez. |
| `Audiences` | Pelo menos um. O token tem de transportar um deles. |
| `TenantClaim` | A claim que contém o id do inquilino. Predefinição `tid`. |
| `RequiredClaims` | Claims que o token tem de transportar, cada uma com o único valor permitido. |
| `AllowDelegatedTokens` | Predefinição `false`: um token emitido para uma pessoa com sessão iniciada, seja um token de acesso ou um ID token, é recusado. |

O anfitrião não arranca com uma entrada incompleta nem com uma chave mal escrita em `Scim:ExternalIssuers`.

Um token é aceite quando tudo isto se verifica:

- está assinado por uma das chaves do emissor com `RS256`, `RS384`, `RS512`, `PS256`, `PS384`, `PS512`, `ES256`, `ES384` ou `ES512`;
- tem um `exp`, está dentro da validade e transporta um dos `Audiences`;
- `iss` é igual a `Issuer` com a claim de inquilino do próprio token no lugar de `{tenantid}`;
- a menos que `AllowDelegatedTokens` esteja ativado, não tem `scp` e mostra ser o token da própria aplicação: não tem `nonce`, e ou diz `idtyp: app`, ou indica um cliente (`appid`, `azp` ou `client_id`) e o seu `sub` está ausente, é esse cliente, ou é igual ao seu `oid` sem que o token tenha um claim `scope`. Para um fornecedor cujos tokens de aplicação não se enquadrem em nenhum dos dois casos, ative `AllowDelegatedTokens` juntamente com `RequiredClaims` que só o token da aplicação tenha;
- todas as claims em `RequiredClaims` correspondem.

Defina `RequiredClaims`. Sem isso, é aceite qualquer aplicação que consiga obter um token desses para um inquilino que uma organização detenha.

As chaves de assinatura são guardadas em cache durante `Cache:OidcDiscoveryCacheMinutes`. Um id de chave desconhecido faz com que sejam obtidas de novo, no máximo uma vez em 30 segundos. Se não puderem ser obtidas, as chaves em cache servem durante até 24 horas.

### Definições da organização {#organization-settings}

Uma organização indica quais os inquilinos que são seus, e como os nomes do seu diretório correspondem a funções, em `/api/v1/organizations/{id}/scim` (a [API de administração](admin-api#scim-settings) tem as rotas e os códigos de erro):

```json
{
  "externalTenants": [{ "issuer": "entra-v1", "tenantId": "a-tenant-guid" }],
  "roleMap": { "OrgAdmin": ["Administrator"], "User": ["Member"] },
  "defaultRole": "Member",
  "groupRoles": { "Billing team": ["Auditor"] }
}
```

Um inquilino de um emissor pertence a uma única organização. Uma alteração aplica-se ao pedido SCIM seguinte em todas as instâncias.

### Membros {#members}

- `GET /scim/v2/Users` lista todos os membros da organização, seja qual for a forma como aderiram. `active` é `true` quando a associação está `active` e a conta não está fechada.
- A associação guarda o nome que o diretório dá à pessoa, em `scim`: `userName`, `externalId` e `createdAccount` (o SCIM criou a conta; um diretório que elimina a pessoa e a volta a criar mantém-no). A [API de membros](admin-api#list-members) mostra-o. No SCIM, `userName` é esse valor, ou então o email da conta. `refusedUserName` é um nome que o diretório enviou e que não foi aplicado ([Alterar pessoas](#changing-people)). Depois de um pedido alterar os `roles` da pessoa, `roleNames` guarda os nomes que o diretório atribuiu: remover um retira apenas o que nenhum outro nome atribuído dá.
- `userName eq` compara com esse valor, depois com o email e depois com um `userName` que a associação recorda como recusado (`scim.refusedUserName`, ver [Alterar pessoas](#changing-people)), sem distinguir maiúsculas de minúsculas. `externalId eq` compara com esse valor exatamente.
- `startIndex` e `count` funcionam (predefinição 100, máximo 200; `count=0` devolve apenas o total), tal como `cursor`. `totalResults` é sempre o total.

### Adicionar pessoas {#adding-people}

`POST /scim/v2/Users` responde `201` quando cria uma conta, adiciona uma existente ou liga um membro que o diretório ainda não tinha identificado.

- `userName` é obrigatório. O seu domínio tem de ser um [domínio verificado](organizations#verified-domains-and-automatic-membership) desta organização, ou um subdomínio que nenhuma outra organização tenha verificado. Caso contrário: `400 invalidValue`. Um domínio cuja reivindicação [expirou](organizations#re-checking-a-verified-domain) não admite ninguém de novo, nem num subdomínio que não esteja verificado por si próprio, por isso um utilizador que não seja já um membro ativo ou suspenso da organização também é `400 invalidValue`, enquanto um membro que o diretório ainda não nomeou fica ligado. Um endereço no domínio não é confirmado nem é motivo para trazer uma conta de outro lugar.
- O email da conta é o email principal, ou então o email de trabalho, ou então `userName`. A regra de domínio do `userName` acima não se aplica a este endereço: uma conta nova pode ter um fora dos domínios verificados da organização, ou num domínio expirado.
- Uma conta existente com esse email adere. É `409 uniqueness` se a conta não for membro, o seu email não estiver no domínio desta organização e não tiver sido criada para esta organização. Quem o diretório tinha ligado quando um administrador o removeu pode voltar a ser adicionado.
- Uma conta existente que nunca confirmou o email perde, imediatamente antes de o diretório desta organização a ligar pela primeira vez, tudo o que permitia iniciar sessão nela: palavra-passe, segundos fatores, logins externos, sessões e grants. Quando um início de sessão da empresa removido desta forma envia um endereço diferente do da conta, o início de sessão seguinte da pessoa através dele não encontra nem o login nem a conta e cria uma segunda conta (com as contas just-in-time desligadas, é recusado com `access_denied`). O caminho de volta é [associar o identificador](admin-api#link-external-identity) à primeira conta (`POST /api/v1/profile/{userId}/identities`, com o `provider` e o `providerKey` que a segunda conta lista em `externalLogins`). A conta regista que foi [adotada](self-service-sso#adopting-an-account-that-never-confirmed-its-email), pelo que eliminar uma pessoa adotada desta forma e voltar a criá-la não remove nada, nem voltar a adicionar alguém que um administrador removeu enquanto o diretório a tinha ligada. Uma conta ligada por uma versão anterior não tem esse registo: se a organização também não o tiver (o `DELETE` eliminou a associação, ou um administrador removeu ou adicionou a pessoa antes desta versão), a criação seguinte conta como a primeira. Uma criação que as aplicações recusem não altera nada. Para uma pessoa convidada para esta organização que ainda não aceitou, a ligação do convite continua a funcionar, a não ser que a conta tenha também um token de alteração de palavra-passe por usar, entregue por um início de sessão: esse é removido e a ligação com ele, por isso envie o convite de novo.
- Um membro que já esteja ligado é `409`. O mesmo acontece com um `userName` ou `externalId` que outro membro desta organização tenha. A exceção é um `PUT` ou `PATCH` que desativa a pessoa, veja abaixo.
- Uma conta nova fica com `organizationId` definido como a organização, a não ser que o seu email esteja no domínio verificado de outra organização. O seu email só é confirmado se estiver no domínio da organização, ou se uma aplicação de aprovisionamento responder `emailVerified`.
- Este diretório nunca altera o nome nem o email de uma conta no domínio de outra organização, e não pode mover uma conta para um endereço desses. Depois de uma pessoa assim ser eliminada, voltar a adicioná-la dá `409`.
- `active` omitido significa `true` para quem está a ser adicionado. Aceita um booleano ou as cadeias `"True"` e `"False"`.

### Alterar pessoas {#changing-people}

`PUT` e `PATCH` sobre quem não é membro são `404`.

- `active: false` suspende a associação; `active: true` torna-a `active`.
- `active: true`, por um `PUT` ou um `PATCH`, sobre alguém que ainda não é um membro ativo ou suspenso exige o que o `POST` exige, do endereço atual da conta, de qualquer `userName` que a associação guarde (incluindo um recusado) e do que o pedido indica: cada um tem de estar num domínio que esta organização verificou (decide o domínio verificado mais específico, pelo que um subdomínio verificado por outra organização não é desta), que os domínios próprios do token permitam e cuja reivindicação não tenha [expirado](organizations#re-checking-a-verified-domain). Caso contrário, `400 invalidValue`, como no `POST`. Isto abrange quem foi convidado e não aceitou, e quem ficou suspenso por uma adesão que não admitiu ninguém. Desativar uma pessoa assim enquanto uma dessas verificações a recusa deixa-a como alguém que nunca foi admitido, e um `POST` posterior que não mencione `active` mantém-na desativada. Associá-la depois, com um `PUT` ou com um `PATCH` de `externalId` ou `userName`, não altera isso, nem o altera voltar a indicar que está desativada. Assim, quem foi convidado num endereço fora dos domínios desta organização e depois associado pelo diretório não é ativado por este: um `PUT` ou `PATCH` de `active: true` devolve `400`, e um `POST`, `409`. Passa a estar ativo ao aceitar o convite, ou quando um administrador o ativa. Depois de o diretório o ter desativado, o convite já não pode ser aceite e só um administrador o ativa. Um `DELETE` remove a associação: depois dele, aceitar o convite já não torna a pessoa membro, um `POST` continua a devolver `409` e um administrador tem de a adicionar de novo. Quem foi desativado e é membro (entre eles, alguém que o diretório criou, ou convidou, e desativou enquanto essas verificações passavam) continua a ser membro: `active: true` volta a ativá-lo sem essas verificações, mesmo que o seu domínio tenha entretanto expirado. É intencional: voltar a ativar um membro não é uma nova admissão. Uma mudança de endereço dentro de um domínio expirado deixa o novo endereço por confirmar, também no caso de um membro: ver [nova verificação de um domínio verificado](organizations#re-checking-a-verified-domain).
- `PUT` limpa o nome, o idioma e o `externalId` que omitir; `PATCH` mantém-nos. Nenhum dos dois limpa `userName`, e as funções só mudam quando `roles` é enviado.
- `PATCH` aceita `add` e `replace`, com ou sem `path`, `remove` apenas com `path`, e caminhos filtrados como `emails[type eq "work"].value`. Remover `userName` ou `active`, ou escrever `id`, `meta` ou `groups`, é `400 mutability`.
- O email acompanha um novo `userName` apenas quando o `userName` anterior era o email. Se o endereço então não for alterado (a pessoa não aceitou um convite, a reivindicação de um domínio expirou, outra das regras abaixo ou os domínios do próprio token o recusam), esse `userName` também não é guardado: a resposta mostra o anterior, e o mesmo pedido enviado depois de passada a recusa altera o endereço. A associação recorda o nome recusado como `scim.refusedUserName`, de modo que um diretório que não guarda nenhum `externalId` continua a encontrar a pessoa: `userName eq` encontra-o tal como o anterior, e um `POST` com ele, ou a alteração de outro membro para ele, responde `409`. Um nome que é o endereço de outra conta não é recordado, e um que mais tarde passa a ser o endereço de uma conta deixa de corresponder: pertence a essa pessoa, e um `POST` com ele cria-a. É descartado quando o nome é aplicado ou o diretório envia outro. Quando o pedido dá um novo `userName` juntamente com um valor de `emails` novo e diferente, o `userName` é guardado tal como foi enviado embora o endereço se mantenha, e o mesmo pedido enviado depois de passada a recusa altera o endereço para o valor de `emails`. Um endereço que muda de facto tem de ser [comprovado](#a-change-of-address).
- Um `userName`, `externalId` ou email que outra pessoa tenha é `409`. A exceção é um `PUT` ou `PATCH` com `active: false`: um `userName` ou `externalId` que outro membro tem fica como estava, assim como um email que outra conta tenha ou que não seja um endereço válido (sem `400 invalidValue`), o restante da requisição é aplicado e a resposta mostra os valores armazenados.
- `active: true` sobre alguém cuja criação nunca terminou é recusado como uma criação, com `400 invalidValue`, enquanto a reivindicação do seu domínio estiver [expirada](organizations#re-checking-a-verified-domain).
- O endereço de alguém com um convite em aberto, desta organização ou de qualquer outra, não é alterado. Um pedido que o alteraria não escreve o nome, o idioma nem o e-mail, e a resposta mostra o que está guardado. Um diretório nunca encerra um convite: ativar ou desativar a pessoa, removê-la e voltar a criá-la deixam-no em aberto ([Convites](organizations#invitations) diz o que o encerra).

Uma conta pode pertencer a várias organizações. Esta só pode escrever o **nome, o idioma e o email** quando o email da conta, e o novo, estão no seu domínio verificado, ou quando o SCIM criou a conta para ela, nenhum dos dois emails está no domínio verificado de outra organização e nenhuma outra organização tem a pessoa. Caso contrário, essas alterações são aceites e não aplicadas, e a resposta mostra o que a conta contém. `active`, `roles`, `userName` e `externalId` continuam a aplicar-se. Enquanto a reivindicação do domínio do email atual da conta tiver [expirado](organizations#re-checking-a-verified-domain), o domínio por si só não muda nenhum endereço: um novo email só é escrito quando o SCIM criou a conta para esta organização.

A biblioteca não guarda atributos enterprise, moradas, números de telefone nem fotografia vindos do SCIM. Esses, e outros atributos que não guarda, são aceites e ignorados.

### Contas e `active` {#accounts-and-active}

`Scim:DeactivateAccounts` (predefinição `false`) indica se um diretório também fecha contas:

| Pedido | Desativado | Ativado, para uma conta que a organização gere |
|---|---|---|
| `active: false` | suspende a associação | também fecha a conta |
| `DELETE` | remove a associação | também fecha a conta |
| `active: true`, ou um `POST` que adiciona a pessoa | torna a associação `active` | também abre uma conta fechada |

Uma conta fechada não pode iniciar sessão, e as suas sessões e concessões são revogadas. **Uma conta fechada impede a pessoa em todas as organizações.** A conta nunca é eliminada.

É o **email** da conta, e não o seu `userName`, que decide se a organização a gere:

- num domínio verificado desta organização: gerida;
- num domínio verificado de outra organização: não gerida, seja qual for o `userName`;
- em nenhum domínio verificado: gerida apenas se a conta tiver sido criada para esta organização (`createdAccount`, ou o `organizationId` da conta). Um anfitrião que importe pessoas tem de definir um dos dois.

Enquanto a reivindicação sobre o domínio estiver [expirada](organizations#re-checking-a-verified-domain), uma conta que detém um convite para esta organização que ninguém aceitou, e que não foi criada para ela, não é gerida: pode pertencer ao novo titular do domínio.

Numa conta que a organização não gere, `active` e `DELETE` alteram apenas a associação, e nenhum dos dois abre uma conta que esteja fechada. A organização abre uma conta fechada que gere, seja quem for que a tenha fechado. Voltar a desativar a definição não abre a conta de ninguém. Os tokens com âmbito de cliente não são afetados por ela.

`DELETE` também remove a pessoa dos grupos da organização, responde `204` e é `404` quando repetido. Como na remoção pela API, também limpa o `organizationId` da conta quando ele nomeia esta organização e o e-mail da conta está em um dos domínios verificados da organização. Caso contrário o valor permanece, para que o diretório possa adicionar a mesma pessoa de novo. Quando esse valor, ou `AllowAutoMembership` no caso de um e-mail do domínio, ainda a faria entrar, a associação não é eliminada, mas mantida como [`removed`](organizations#granting-membership): nenhum token nomeia a organização para essa pessoa, o SCIM e a API de membros não a mostram, e um login não a volta a adicionar. (Uma organização com `RequireMembershipForTokens` desativado continua a ser nomeada num pedido que a peça.) Nos restantes casos a associação é eliminada, e a pessoa volta a ser membro se `AllowAutoMembership` for ativado mais tarde ou se iniciar sessão pela ligação SSO própria da organização. `DELETE` não chama nenhuma aplicação de aprovisionamento: uma aplicação toma conhecimento pelo [evento](organizations#organization-events) `organization.member.removed`.

### Verificação de lugares {#seat-check}

Quando `active` ativa alguém (um membro novo, um convidado ou suspenso, ou uma conta fechada que está a ser aberta), todas as aplicações de aprovisionamento são consultadas primeiro: [Admissão na organização](provisioning#organization-admission). Uma recusa é `400 invalidValue` com o motivo da aplicação. Qualquer outra falha é `503`, e o pedido pode ser enviado de novo.

### Funções {#roles}

Os utilizadores com âmbito de organização têm `roles`. Um mapa de funções transforma os nomes do diretório em [funções da organização](organizations#organization-scoped-roles). O anfitrião define uma predefinição para todas as organizações:

```json
{ "Scim": { "RoleMap": { "OrgAdmin": ["Administrator"], "User": ["Member"] }, "DefaultRole": "Member" } }
```

- O `roleMap` próprio de uma organização substitui todo o `Scim:RoleMap`. O seu `defaultRole` tem precedência sobre `Scim:DefaultRole`, e `Member` é usado quando nenhum está definido. Os nomes são comparados sem distinguir maiúsculas de minúsculas. A biblioteca não traz nenhum mapa.
- O diretório gere apenas as funções que o mapa nomeia, e a função predefinida. Qualquer outra função, como `AccountOwner`, nunca é adicionada nem removida.
- Um valor que o mapa não nomeie é ignorado e registado. Um membro que fique sem nenhuma função gerida recebe a predefinida.
- `roles` numa resposta lista os nomes do mapa para as funções que a pessoa detém. O primeiro é marcado como `primary`.
- Um `remove` por filtro aceita `roles[value eq "…"]` ou `roles[primary eq "…"]`. Qualquer outro filtro é `400 invalidFilter`.

### Grupos {#groups}

- Os grupos pertencem à organização. Todas as suas credenciais com âmbito de organização veem os mesmos; qualquer outro grupo é `404`.
- Todos os membros de um grupo têm de ser membros da organização. `POST` e `PUT` são recusados por inteiro com `400 invalidValue`, identificando cada membro recusado. `PATCH` aplica os outros e depois responde `400`.
- `externalId` é único dentro da organização. `Auth:MaxScimGroupsPerClient` é o número máximo de grupos que uma organização pode ter (`403`), e `Auth:MaxScimGroupMembers` aplica-se.
- `groupRoles`, nas definições da organização, mapeia o `displayName` de um grupo, sem distinguir maiúsculas de minúsculas, para funções. Contam como as outras funções do membro e são mantidas à parte delas: consulte [Funções com âmbito de organização](organizations#organization-scoped-roles). Os `roles` do SCIM não as mostram.
- O [mapeamento de grupos para funções](#group-to-role-mapping) ao nível de todo o inquilino nunca lê os grupos de uma organização.
- A claim `groups` lista os grupos de uma organização apenas num token emitido para essa organização a um membro `active`.
- As aplicações com `ReceiveGroups` são consultadas sobre cada alteração: [Callbacks de grupos](provisioning#group-callbacks).
- `503` significa que uma aplicação ou um armazenamento falhou. Envie o pedido de novo.

### Auditoria e eventos {#audit-and-events}

O ator de auditoria é `scim:{clientId}/token/{tokenId}` para um token da biblioteca e `scim:organization:{orgId}` para um externo. As ações são `scim.organization_member_added`, `scim.organization_member_linked`, `scim.user_created`, `scim.user_replaced`, `scim.user_patched`, `scim.user_deleted`, `scim.group_created`, `scim.group_replaced`, `scim.group_patched` e `scim.group_deleted`, cada uma com o id da organização.

O `IAuthHook` é informado de uma conta nova e de uma conta alterada, nunca de uma eliminação. As alterações de associação disparam os [eventos de organização](organizations#organization-events). Uma alteração apenas de `userName` ou `externalId` não dispara nenhum, e um pedido recusado também não.

## Uma mudança de endereço {#a-change-of-address}

Um diretório envia o mesmo pedido quando muda o nome de uma pessoa e quando entrega uma conta a outra. Por isso, depois de um `PUT` ou `PATCH` SCIM dar a uma conta outro endereço de email, nada do que a conta tinha antes a abre até o novo endereço ser comprovado. Isto vale para um token com âmbito de cliente, e para o diretório de uma organização onde este [pode escrever o endereço](#changing-people).

Uma mudança de maiúsculas ou minúsculas não é uma mudança de endereço. Uma conta reposta, enquanto o novo endereço ainda não foi comprovado, no último endereço para o qual foi comprovada abre como antes. As sessões que terminaram continuam terminadas.

Um diretório de um token com âmbito de cliente que envia um endereço em `userName` e outro em `emails`, em pedidos `PATCH` separados, muda o endereço da conta de cada vez, e cada mudança termina a sessão da pessoa.

### Até o endereço ser comprovado {#until-the-address-is-proven}

- A sessão da pessoa é terminada. Os tokens de atualização, os códigos de autorização, os códigos de dispositivo e as ligações já enviadas deixam de funcionar. `/connect/authorize`, a aprovação de dispositivo, dar um consentimento, responder a um pedido de aprovação e alterar segundos fatores recusam de imediato uma sessão anterior. Nos outros sítios, esta dura até à sua próxima verificação do carimbo de segurança (`Auth:SecurityStampRevalidationMinutes`, 30 por predefinição), e até lá ainda pode ler a sessão e a lista de aplicações (`GET /api/auth/session`, `GET /api/auth/apps`), ler e alterar o perfil, listar e revogar consentimentos e grants, listar pedidos de aprovação, consultar e recusar um código de dispositivo, terminar a sessão e, com [sessões do lado do servidor](auth-api#sessions-self-service), listar as sessões da conta e terminá-las, incluindo as abertas desde a mudança, juntamente com os respetivos tokens de atualização.
- `/connect/userinfo` recusa um token de acesso anterior com `401`, uma troca de tokens recusa um como seu `subject_token` com `invalid_grant`, e a [introspeção](auth-api#token-introspection-rfc-7662) responde `active: false`. Como `actor_token`, do qual só se verifica que é um token válido do cliente que faz o pedido, um token anterior é aceite e não altera nada no resultado. Uma API que verifica os tokens de acesso por si própria aceita um até expirar.
- A introspeção responde `active: false` para todos os tokens da conta até o endereço ser comprovado, incluindo um que um administrador tenha emitido desde a mudança.
- A comprovação não traz nada de volta. Um token de acesso ou um token de atualização anterior a ela continua recusado, tal como o que é resgatado a partir de um início de sessão ou de uma aprovação de dispositivo que estava em curso quando o endereço mudou.
- À palavra-passe correta, ou a uma passkey, a resposta é `403 address_changed`. Uma palavra-passe errada recebe a mesma resposta que antes.
- Um início de sessão da empresa que a conta já tem, quando não comprova o endereço, é devolvido com [`error=address_changed`](auth-api#sign-in-rule-refusals).
- Quando uma reposição de palavra-passe [não é uma via de entrada](#how-the-person-gets-back-in), um início de sessão da empresa diz antes `address_changed_contact_admin`, e o mesmo faz uma passkey sob uma regra de login que exclui a palavra-passe e ainda permite passkeys. Uma palavra-passe aí, e uma passkey num domínio encaminhado ou sob uma regra que exclui as passkeys, recebem a mesma resposta que em qualquer conta; sob uma regra que só permite um início de sessão da empresa, isso é `403 sign_in_method_not_allowed`. A aplicação de login mostra o novo código sem ligação de reposição.
- `EmailConfirmed` e `email_verified` não indicam se o endereço está comprovado. Uma mudança feita por um token com âmbito de cliente deixa-os como estavam. O diretório de uma organização só confirma o novo endereço quando este está no domínio verificado da organização e essa reivindicação não [expirou](organizations#re-checking-a-verified-domain).

### Como a pessoa volta a entrar {#how-the-person-gets-back-in}

Um início de sessão da empresa que a conta já tem, e a confirmação por um administrador, mantêm os métodos de início de sessão da conta e revogam os seus grants mais uma vez, mantendo as ligações de palavra-passe enviadas para o novo endereço.

**Com um início de sessão da empresa que a conta já tem.** Um início de sessão através dele abre a conta, que mantém a sua palavra-passe, passkeys, segundos fatores e inícios de sessão da empresa. O fornecedor tem de enviar o novo endereço e não pode dizer `email_verified: false`. O domínio não pode estar encaminhado para outra ligação. E a ligação tem de ser uma que poderia [adotar a conta](self-service-sso#domains-an-organization-has-verified) por esse endereço, ou uma de confiança para ele: pertence à organização que verificou o domínio, com uma reivindicação que não expirou, ou não pertence a nenhuma organização e ou indica o domínio em `AllowedDomains` ou nenhuma organização o verificou. Quando o fornecedor identifica as pessoas pelo endereço, o endereço antigo fica na conta como início de sessão também depois disto: [remova-o](#what-an-administrator-can-do) antes de esse endereço passar para outra pessoa.

Numa ligação sem organização e sem `AllowedDomains`, num domínio que nenhuma organização verificou, essa comprovação é apenas a palavra do fornecedor, também quando o fornecedor não diz se o endereço está verificado. Quando um fornecedor deixa as pessoas editarem o seu próprio endereço, dê à ligação `AllowedDomains`, o que recusa qualquer outro domínio, ou verifique o domínio, o que impede uma ligação de comprovar um endereço nele a não ser que pertença a essa organização ou indique o domínio. Nenhuma das duas coisas impede uma pessoa de escolher o endereço de um colega num domínio para o qual a ligação é de confiança, pelo que o fornecedor tem de ser um em que só um administrador possa alterar o endereço.

**Com uma reposição de palavra-passe.** [Esqueci a palavra-passe](auth-api#forgot-password) envia uma ligação para o novo endereço, também no caso de uma conta sem palavra-passe. Uma reposição não é uma via de entrada quando o domínio do novo endereço está encaminhado para uma ligação, ou uma [regra de login](organizations#sign-in-rules) exclui a palavra-passe: aí não é possível iniciar sessão com palavra-passe, e nada é enviado. A reposição remove primeiro a palavra-passe anterior, os segundos fatores, as passkeys e os inícios de sessão da empresa, pelo que a pessoa os volta a configurar.

**Como alguém novo.** Uma reposição de palavra-passe, um primeiro início de sessão com um início de sessão da empresa que a conta não tinha e uma conta [reivindicada através de registo](user-upgrade) contam todos como alguém novo: o que a conta tinha antes é removido e depois ela abre. Quando uma reposição não é uma via de entrada, a conta também não pode ser reivindicada através de registo. Um fornecedor que identifica uma pessoa pelo endereço (um NameID SAML `emailAddress`, ou um `sub` que é o endereço) envia um início de sessão novo depois de uma mudança de endereço, pelo que é isto que as suas pessoas obtêm. Quando a ligação não pode adotar a conta, esse início de sessão é recusado com `access_denied`.

Um início de sessão da empresa não faz a pessoa entrar quando:

- o fornecedor envia um endereço diferente do da conta: ainda o antigo, ou um alias que envia sempre. Confirme o endereço como administrador, antes de qualquer reposição de palavra-passe, que removeria também o início de sessão da empresa. Num domínio encaminhado, a confirmação é então a única forma de voltar a entrar. A confirmação não ajuda quando esse início de sessão da empresa não está na conta: a pessoa nunca o usou, ou foi removido por um administrador, por uma reposição de palavra-passe ou por um convite reenviado. Se a ligação criar contas (`JitProvisioningEnabled`), o início de sessão da pessoa cria então uma segunda conta, vazia. Os inícios de sessão posteriores com o mesmo identificador abrem também essa segunda conta, mesmo quando enviam o novo endereço. Se a ligação não criar contas, o início de sessão é recusado com `access_denied`. Para que o início de sessão abra a primeira conta, associe-o a essa conta (`POST /api/v1/profile/{userId}/identities`): ver **Fundir uma segunda conta** abaixo.
- os `AllowedDomains` da ligação não indicam o novo domínio. O início de sessão é recusado com `access_denied` até indicarem, e confirmar o endereço não altera isso.
- a pessoa também pertence a outra organização, e a organização da ligação não verificou o novo domínio ou essa reivindicação expirou. Confirme o endereço, ou deixe a pessoa repor a palavra-passe quando a reposição for uma via de entrada.
- o fornecedor identifica a pessoa pelo endereço e a ligação não pode adotar a conta. O novo identificador é um início de sessão novo, pelo que confirmar por si só não ajuda, e depois da confirmação também não é enviada nenhuma reposição a uma conta sem palavra-passe. Reponha primeiro, quando a reposição for uma via de entrada, ou [ligue o novo identificador](admin-api#link-external-identity) (`POST /api/v1/profile/{userId}/identities`).

### O que um administrador pode fazer {#what-an-administrator-can-do}

**Confirmar o endereço**, quando a conta continua a ser da mesma pessoa. Envie `PUT /api/v1/profile` com `emailConfirmed: true` e o novo endereço da conta como `email`, também quando a conta já aparece como confirmada. Sem `email`, ou com outro endereço, a resposta é `409 confirmed_email_required` e nada muda, pelo que um formulário que devolve `emailConfirmed: true` em cada gravação não confirma um endereço que ninguém viu. `POST /api/v1/profile/confirm-email` faz o mesmo com o token de um email de verificação.

Quando o fornecedor identifica as pessoas pelo endereço, o endereço antigo fica na conta como início de sessão. Antes de esse endereço passar para outra pessoa, [remova esse início de sessão](admin-api#unlink-external-identity) (`DELETE /api/v1/profile/{userId}/identities/{provider}/{externalUserId}`); caso contrário, o início de sessão da empresa dessa pessoa abre esta conta.

**[Reenviar o convite](admin-api#resend-invite)** para começar a conta de novo: o que ela tinha é removido e é enviada uma ligação para o novo endereço. Quando uma reposição [não é uma via de entrada](#how-the-person-gets-back-in), é recusado com `409 address_confirmation_required` e nada é removido: a ligação definiria uma palavra-passe que não inicia sessão em lado nenhum. Em vez disso, confirme o endereço.

**Fundir uma segunda conta**, quando um início de sessão da empresa criou outra para a mesma pessoa: [associe o identificador](admin-api#link-external-identity) à primeira conta (`POST /api/v1/profile/{userId}/identities`, com o `provider` e o `providerKey` que a segunda conta lista em `externalLogins`), e confirme o endereço da primeira conta quando ainda estiver pendente. O início de sessão da empresa abre então a primeira conta, e a segunda pode ser [eliminada](admin-api#delete-user).

Uma palavra-passe definida por um administrador não comprova o endereço. Também não o comprova a pessoa seguir a ligação que um administrador envia com [`send-verification-email`](admin-api#send-verification-email), que só vai para um endereço não confirmado.

### Antes de uma empresa mudar para um novo domínio {#before-a-company-moves-to-a-new-domain}

Configure primeiro o novo domínio na ligação dela. Acrescente-o a `AllowedDomains`, quando a ligação os tem, e no caso de uma organização [verifique-o](organizations#domain-verification). Altere depois os endereços no diretório. Uma ligação que tem `AllowedDomains` sem o novo domínio recusa toda a gente nele.

### Uma pessoa nova precisa de uma entrada nova {#a-new-person-needs-a-new-entry}

Quando uma conta vai passar para outra pessoa, não mude o nome da entrada do diretório. Acrescente uma entrada nova para a pessoa nova e remova a antiga. Uma entrada com o nome mudado pode manter o identificador com que o fornecedor inicia sessão (o `sub` do OIDC, ou um NameID SAML persistente). É então tomada pelo novo nome de uma mesma pessoa: o primeiro início de sessão da empresa da pessoa nova abre a conta, que ainda tem a palavra-passe, as passkeys e os segundos fatores da pessoa anterior.

### O que é guardado {#what-is-stored}

Enquanto o endereço não está comprovado, a conta tem o atributo personalizado `authagonal:server_record_no_registration_can_write:address_moved_not_proven`. Um anfitrião com o seu próprio `IUserStore` tem de persistir `CustomAttributes`. Quando os outros atributos personalizados da conta não lhe deixam espaço, a mudança de endereço é recusada com um `400 invalidValue` SCIM e nada é escrito. Um pedido que torna a pessoa inativa não é recusado por isto: o endereço mantém-se e o resto é aplicado. O pedido de um token com âmbito de cliente é aplicado da mesma forma quando a pessoa já estava inativa e continua assim.

## Limitações conhecidas {#known-limitations}

- **Tamanho dos grupos:** um grupo está limitado a `Auth:MaxScimGroupMembers` (10 000 por predefinição), e o fornecedor de armazenamento tem um limite próprio, porque um grupo é um único item armazenado: 1 MiB no Azure Table Storage, onde cabem os 10 000 predefinidos, e 400 KB no DynamoDB, cerca de 10 500 membros com identificadores de 36 caracteres. Um grupo que o fornecedor não consiga conter é recusado com `400` `invalidValue` e fica como estava.
- **Sem operações em massa:** os utilizadores e os grupos têm de ser aprovisionados individualmente.
- **Sem ordenação:** as listagens de utilizadores devolvem a ordem do armazenamento com paginação por cursor; as listagens de grupos são ordenadas por data de criação.
- **Sem gestão de palavras-passe:** os utilizadores aprovisionados por SCIM autenticam-se apenas através de SSO.
- **Tombstone, não apagamento:** `DELETE` desativa o recurso e marca-o com um tombstone (um `GET` posterior devolve 404, conforme a §3.6 da RFC 7644) em vez de remover permanentemente o registo local do utilizador. Para o apagamento, utilize a API de administração.
- **Ids de cliente:** não comece um id de cliente por `organization:`. Os grupos das organizações são guardados sob esse prefixo.
- **Criações simultâneas:** dois `POST` no mesmo momento podem dar a dois membros de uma organização o mesmo `externalId`.
- **Um `externalId` ocupado durante uma criação:** um `POST` para `/scim/v2/Users` cujo `externalId` é tomado por outra conta enquanto está a ser escrito responde `500` e deixa a conta criada sem o índice de `externalId` e sem aprovisionamento nas aplicações. Um `POST` repetido responde `409` por causa do seu `userName`.
- **Uma alteração recusada duas vezes:** um `PUT` ou `PATCH` que perde um `externalId` para outra conta, e não consegue repor a sua, porque entretanto foi novamente escrita ou porque o endereço que tinha já foi ocupado, responde `500` com a alteração ainda aplicada, incluindo o `externalId` na conta, enquanto o índice continua a apontar para a outra conta. Nada do que se segue à escrita é executado: uma alteração que desativou a conta deixa as respetivas concessões até o pedido ser enviado de novo, o que responde `200`, as revoga e executa os `IAuthHook`. O índice continua a apontar para a outra conta.
