---
layout: default
title: Organizações
nav_order: 14
locale: pt
---

# Organizações

Uma organização é um cliente dentro do seu inquilino. Uma implementação pode servir muitas: cada uma tem a sua própria identidade, os seus próprios membros e o seu próprio `org_id` nos tokens que as suas aplicações recebem.

## Descrição geral {#overview}

Antes das organizações, um registo de utilizador continha uma cadeia `OrganizationId` (escrita pelo aprovisionamento TCC ou por uma vinculação de token SCIM), e essa cadeia era emitida como a claim `org_id`. Não havia onde indicar o que a organização *era*, quem lhe pertencia, ou se era sequer possível autenticar em nome dela.

Uma `Organization` dá-lhe um registo: um id opaco imutável, um slug imutável e único no inquilino, um nome de apresentação, um indicador de ativação, um conjunto de metadados e uma substituição da personalização visual. Uma `OrganizationMembership` regista quem pertence à organização, e é o que efetivamente autoriza a emissão de um token para essa organização.

**Para que serve.** Um ISV cujo produto é implementado por cliente (uma instância da aplicação, uma base de dados, resolvida pelo nome do anfitrião) regista um inquilino e uma organização por cliente. A sua aplicação lê o `org_id` do token de acesso e recusa tudo o que não seja a instância que está a servir. A decisão de encaminhamento que a aplicação costumava tomar por si passa a ser tomada pelo servidor de autorização e comprovada por uma claim assinada.

**O inquilino continua a ser a fronteira de isolamento.** Uma chave de assinatura, um emissor, um armazenamento de utilizadores. Uma organização particiona a identidade *dentro* dessa fronteira; não cria uma segunda. Duas organizações no mesmo inquilino partilham um diretório de utilizadores, e um utilizador pode pertencer a várias.

**Ainda não suportado:**

- **Sem seletor de organização.** Um utilizador que pertença a várias organizações, num pedido que não indique nenhuma, recebe `account_selection_required`, um erro a que a relying party pode reagir repetindo o pedido com um parâmetro. Não existe nenhum ecrã alojado que lhe peça para escolher.
- **Sem administração delegada de organizações.** Não existe nenhuma permissão que permita ao próprio administrador de um cliente gerir os seus membros.

## Criar uma organização {#creating-an-organization}

As organizações são guardadas através de `IOrganizationStore`. É necessária uma implementação durável antes de se poder criar qualquer uma. A predefinição integrada é vazia e só de leitura, e recusa escritas com uma mensagem que identifica o registo em falta. Isso é deliberado: os registos de organização decidem a emissão de tokens, e um dicionário local ao processo continuaria a emitir tokens em todos os nós que não tivessem visto uma revogação.

Um armazenamento de organizações próprio tem de persistir `Organization.SignInRules`, `Organization.Scim` e `Organization.DomainsCheckedAt` e, em cada domínio, `LastConfirmedAt`, `FirstMissedAt`, `LastMissedAt`, `MissedChecks`, `LapsedAt`. Um armazenamento de associações próprio tem de persistir `GroupRoles` e `NeverAdmitted` de uma associação e toda a sua ligação `Scim`, com `TurnedOff` e `RefusedUserName` entre os seus campos. Um armazenamento de tokens SCIM próprio tem de persistir `ScimToken.OrganizationScoped`: um token com âmbito de organização lido sem ele é recusado com `401`. Um armazenamento de grupos SCIM próprio tem de definir um novo `ScimGroup.WriteId` em cada escrita, e persisti-lo, bem como `ScimGroup.Unconfirmed`.

```csharp
await organizationStore.UpsertAsync(new Organization
{
    Id = "org_7f3a",              // opaque, immutable, emitted as org_id
    Slug = "international-sos",   // tenant-unique, immutable, emitted as org_slug
    DisplayName = "International SOS",
    CreatedAt = DateTimeOffset.UtcNow,
});
```

`Slug` tem de corresponder a `^[a-z0-9](?:[a-z0-9-]{0,62}[a-z0-9])?$`: de 1 a 64 caracteres de letras minúsculas, algarismos e hífenes interiores, sem hífen inicial ou final. Minúsculas porque o parâmetro `organization` é convertido em minúsculas antes da pesquisa pelo slug, pelo que um slug com maiúsculas seria um valor que nenhum pedido conseguiria alguma vez resolver.

`Slug` tem de ser único no inquilino, e **os ids e os slugs partilham um único espaço de nomes**: um armazenamento rejeita uma inserção/atualização cujo slug já pertença a outra organização e, da mesma forma, uma cujo slug seja igual ao id de outra organização, ou cujo id seja igual ao slug de outra. Dois registos a responder ao mesmo valor fariam com que o parâmetro `organization` significasse uma organização enquanto todos os ids guardados significariam outra.

`Id` tem de corresponder a `^[A-Za-z0-9._~-]{1,200}$`: a mesma forma que o parâmetro `organization`, para que todos os ids possam sempre ser enviados como tal. Um id fora dessa forma é um id que nenhum pedido consegue selecionar, e um cliente restrito a ele recusaria todos os pedidos.

`Id` **deve** também conter pelo menos um carácter que um slug não pode conter: uma letra maiúscula, `.`, `_` ou `~`. Os ids e os slugs partilham um único espaço de nomes de pesquisa, e um valor todo em minúsculas é resolvido primeiro como slug, pelo que um id que tenha ele próprio a forma de um slug poderia mais tarde ser recusado na criação porque alguém ficou com esse slug, ao passo que um id que contenha um carácter não permitido em slugs nunca o pode ser. A forma recomendada para novos ids é um valor opaco com o prefixo `org_` (`org_7f3a9c`): `_` não é válido num slug, pelo que o prefixo, por si só, o garante. Não é imposta nenhuma convenção, e os valores que já estão no campo são arbitrários: provêm da resposta `/try` do TCC de uma aplicação a jusante (`TccProvisioningOrchestrator`) ou da vinculação de um token SCIM feita por um operador (`ScimToken.OrganizationId`, gravado nos novos utilizadores por `ScimUserEndpoints`).

Tanto `Id` como `Slug` são, na prática, imutáveis. As relying parties comparam-nos com a instância que estão a servir e vão codificá-los de forma fixa, pelo que alterar qualquer um deles provoca uma interrupção de serviço sem nenhuma mensagem de erro. `DisplayName` pode ser alterado livremente e é o que um ecrã apresenta.

## Conceder a associação {#granting-membership}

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

`Status` é `invited`, `active` ou `suspended`. **Só `active` autoriza a emissão de tokens.** O `OrganizationId` da própria conta não vem de uma associação, e uma associação `invited` não lhe retira nada: quem está convidado e cuja conta já indica a organização continua a receber `org_id` (regra 5 mais abaixo). Suspender em vez de eliminar mantém o registo de quem convidou quem. Um quarto valor, `removed`, só é escrito por um [`DELETE` SCIM](scim#accounts-and-active) do diretório de uma organização, quando eliminar a linha não manteria a pessoa de fora. Não é uma associação: a API de membros e o SCIM não a mostram, e adicionar a pessoa por qualquer um deles escreve uma linha nova no lugar. Um anfitrião que leia `IOrganizationMembershipStore` diretamente vê estas linhas e tem de as ignorar. Um `DELETE` de um administrador sobre uma linha `removed` através da API de membros responde `204` e levanta o bloqueio do diretório: com a adesão automática ligada, uma pessoa que cumpra os requisitos volta a ser membro no token seguinte. Nenhuma rota lista estas linhas.

### Convites {#invitations}

Uma linha `invited` carrega `InvitedByUserId`, `InvitedAt` e os papéis oferecidos ao convidado. A API de administração grava uma quando convida alguém para uma organização ([Convidar pessoas](#inviting-people)), e um host também pode gravar uma por conta própria. A biblioteca promove a linha para `active` (mantendo os papéis, quem convidou e o horário do convite, e definindo `JoinedAt`) em três casos:

- **Ao aceitar o convite.** Definir uma senha pelo link do convite confirma o endereço, e o hook de ativação da biblioteca muda para `active` cada associação `invited` desse usuário e grava `organization.member.joined`.
- **Início de sessão através de uma ligação SAML ou OIDC com âmbito de organização.** O facto de o próprio IdP da organização garantir a pessoa aceita o convite (`FederatedOrganizationBinding`, 0.30.2). Sem isto, um convidado que só alguma vez inicie sessão através de SSO teria um token recusado pela verificação de associação.
- **Associação automática** (abaixo), quando o utilizador cumpre os requisitos. Só regista `JoinedAt` num início de sessão da própria pessoa.

Um [diretório](scim#changing-people) só altera o endereço de uma pessoa quando ela não tem nenhum **convite em aberto**, de nenhuma organização. Um convite está em aberto desde o convite até a pessoa o aceitar, e é encerrado por:

- a pessoa seguir uma ligação enviada por email (confirmação de email, reposição de palavra-passe ou convite): todos os convites em aberto da conta;
- um início de sessão através da ligação SAML ou OIDC da própria organização: o dessa organização;
- um início de sessão da própria pessoa em que a [associação automática](#verified-domains-and-automatic-membership) a admite, ou a encontra já como membro ativo: o dessa organização;
- um administrador adicionar o membro como `active` ou defini-lo como `active`: o dessa organização.

Nada do que um diretório faz o encerra (criar, `active: true`, `PUT`, `PATCH`), nem remover o membro (por um diretório ou um administrador), nem voltar a adicioná-lo. Enquanto está em aberto, a associação está `invited`, ou tem `InvitedAt` e não tem `JoinedAt`. Um administrador que volta a pôr em `invited` um membro que tinha aceitado abre um novo. `JoinedAt` é esvaziado para isso. Alterar uma associação nada regista sobre o endereço, pelo que voltar a enviar o convite manter ou não a sua palavra-passe, os seus fatores e os seus inícios de sessão externos depende da aceitação registada para o seu endereço (ver abaixo). Quando desaparece uma associação com um convite em aberto, a conta regista-o no atributo `authagonal:server_record_no_registration_can_write:never_accepted:{organizationId}`. Eliminar a organização deixa igualmente o seu convite em aberto, com uma exceção, para uma linha de associação que ainda existe quando a organização é eliminada: quando a conta tem uma aceitação registada para o endereço que tem agora, ou quando o diretório de uma organização criou a conta e continua associado a ela, não é escrita nenhuma nota, uma anterior dessa organização é retirada e esse convite deixa de estar em aberto. Se já não houver nenhuma linha, a nota deixada por uma remoção anterior mantém-se. Algumas contas já estão em uso: uma com uma aceitação registada para o endereço que tem agora, uma que já iniciou sessão (um início de sessão registado ou um login externo associado), ou uma que o diretório de uma organização criou e à qual continua associada. Numa conta assim, uma nota sobre uma organização que entretanto foi eliminada deixa de contar como um convite em aberto, pelo que não impede um diretório de mudar o endereço. Em qualquer outra conta continua a contar. Se não houver espaço para essa nota e não se mantiver nenhuma associação removida, o registo desaparece com a associação. Uma conta anota no máximo 20 organizações: se já anotar convites em aberto de outras 20, o que está anotado há mais tempo é descartado para dar lugar ao novo.

Uma linha `suspended` ou `removed` mantém o seu estado em todos estes casos: aceitar regista nela `JoinedAt` e não altera mais nada.

### Domínios verificados e associação automática {#verified-domains-and-automatic-membership}

`Organization.Domains` contém os domínios de e-mail que a organização reivindicou, cada um um `OrganizationDomain { Domain, VerificationToken, CreatedAt, VerifiedAt }`, além dos dados mantidos pela [nova verificação](#re-checking-a-verified-domain) (`LastConfirmedAt`, `FirstMissedAt`, `LastMissedAt`, `MissedChecks`, `LapsedAt`). A data em que a nova verificação consultou pela última vez as reivindicações sãs é uma só para toda a organização, `Organization.DomainsCheckedAt`. `Domain` é armazenado em minúsculas, sem espaços e sem ponto final. A API de administração armazena o domínio reivindicado, comprova o controle por um registro DNS TXT que carrega `VerificationToken` e define `VerifiedAt` ([Verificação de domínios](#domain-verification)). O registro precisa continuar publicado, porque é [verificado novamente](#re-checking-a-verified-domain). Um host com a própria verificação pode registrar o domínio como verificado com `"verified": true`, o que define `VerifiedAt` sem verificação de DNS e não guarda nenhum `VerificationToken`, de modo que nenhum registro é procurado; um que define `VerifiedAt` por conta própria deixa `VerificationToken` vazio pelo mesmo motivo.

`Organization.AllowAutoMembership` (desativado por predefinição) permite que um utilizador adira sem convite. Quando a organização é selecionada **explicitamente** (uma concessão de atualização transportada, o parâmetro `organization`, uma ligação com âmbito de organização ou um cliente restrito exatamente a essa organização) e o utilizador não tem nenhuma associação ativa, este torna-se membro se **todas** as condições seguintes se verificarem:

- a organização está ativada e `AllowAutoMembership` está ativo,
- `AuthUser.EmailConfirmed` é true,
- a parte do email depois do último `@`, em minúsculas, é **exatamente** igual a um domínio com `VerifiedAt` definido e sem `LapsedAt`. Um `acme.com` verificado não admite `user@eu.acme.com`.

`EmailConfirmed` conta independentemente da forma e do momento em que o endereço foi confirmado: uma conta confirmada anteriormente, incluindo por um início de sessão através de outra ligação antes de a organização verificar o domínio, cumpre a condição.

Uma linha em falta é criada como `active` sem funções; uma linha `invited` é promovida; uma linha `suspended` ou `removed` nunca é alterada. Aplica-se na autorização e em cada atualização, pelo que, enquanto o indicador estiver ativo, eliminar a linha de um membro que cumpra os requisitos não o mantém de fora (volta a aderir no seu próximo token); suspenda-o em vez disso. Uma organização herdada apenas de `AuthUser.OrganizationId` nunca é objeto de adesão automática. Cada adesão automática é registada ao nível Information.

Num início de sessão da própria pessoa (autorização, ou um dispositivo que ela aprova), isto aceita o seu [convite](#invitations) para a organização, também quando a linha já está `active`. Uma renovação e um token pedido por um administrador não iniciam a sessão de ninguém: uma linha `invited` é na mesma promovida, sem `JoinedAt`, e o convite continua em aberto até a pessoa iniciar sessão.

### Associação a partir de um token SCIM {#membership-from-a-scim-token}

Um token SCIM emitido com `organizationId` grava esse valor como `org_id` em cada usuário que cria. `POST /api/v1/scim/tokens` rejeita com `400 unknown_organization` um `organizationId` que não designa nenhuma organização (com `400 invalid_request` um malformado), como faz uma conexão SSO, de modo que um token emitido pela API de administração nunca carrega um rótulo que nenhuma organização lista. Quando o id designa uma organização, a criação também grava uma associação `active` sem papéis e registra `scim.organization_member_added` na auditoria. Um token que já carrega um id que não designa nada continua sendo um simples rótulo. Somente na criação: uma sincronização posterior não reetiqueta nem adiciona membros. Veja [SCIM](scim#tagging-a-connectors-users-with-an-organization).

Esse token não fica confinado à organização. Uma credencial [com âmbito de organização](scim#organization-scoped-scim) fica, e aprovisiona os seus membros e grupos.

### Listar e eliminar {#listing-and-deleting}

`IOrganizationStore.ListPageAsync(cursor, limit)` e `IOrganizationMembershipStore.ListByOrganizationPageAsync(organizationId, cursor, limit)` devolvem uma página (`Items` e um `NextCursor` opaco, null na última página). `limit` é ajustado ao intervalo 1..200 e um cursor malformado lança `ArgumentException`. O cursor é baseado em conjunto de chaves, pelo que uma linha adicionada ou removida entre leituras nunca desloca nem repete uma página. Ambos têm implementações predefinidas sobre as listagens não paginadas, pelo que um armazenamento personalizado continua a compilar; os armazenamentos Azure Table substituem-nas por uma consulta de intervalo do lado do servidor.

Eliminar um utilizador através do `DELETE /api/v1/profile/{userId}` de administração, do `DELETE /scim/v2/Users/{id}` do SCIM de um token com âmbito de cliente ou do caminho de recuperação do SCIM também elimina todas as associações que ele detém (`AccountArtefactPurge.PurgeAsync` com um `IOrganizationMembershipStore`; a sobrecarga com três armazenamentos não elimina nenhuma). Um anfitrião com o seu próprio caminho de eliminação tem de passar também o armazenamento de associações, ou as organizações continuam a listar o membro eliminado.

## Administrar organizações por HTTP {#administering-over-http}

A API de administração (`AdminApi:Enabled`, escopo de administração) gerencia organizações, associações, domínios e convites. A página [API de administração](admin-api#organizations) traz cada requisição, cada status de sucesso e cada código de erro; em resumo:

| Rotas | Finalidade |
|---|---|
| `GET /api/v1/organizations`, `POST /api/v1/organizations` | Listar (paginado) e criar |
| `GET /api/v1/organizations/{idOrSlug}`, `PUT /api/v1/organizations/{id}`, `DELETE /api/v1/organizations/{id}` | Ler, atualizar, excluir (os membros, os grupos SCIM da organização e os seus tokens SCIM com âmbito de organização são excluídos junto) |
| `GET /api/v1/organizations/{id}/members`, `POST /api/v1/organizations/{id}/members`, `PUT /api/v1/organizations/{id}/members/{userId}`, `DELETE /api/v1/organizations/{id}/members/{userId}` | Listar, adicionar, alterar status e papéis, remover |
| `POST /api/v1/organizations/{id}/domains`, `POST /api/v1/organizations/{id}/domains/{domain}/verify`, `DELETE /api/v1/organizations/{id}/domains/{domain}` | Reivindicar, comprovar e liberar um domínio de e-mail |
| `GET /api/v1/organizations/{id}/events` | Os [eventos](#organization-events) registados da organização, do mais recente para o mais antigo (404 enquanto os eventos não estiverem ativados) |
| `GET /api/v1/organizations/{id}/sign-in-rules`, `PUT /api/v1/organizations/{id}/sign-in-rules`, `DELETE /api/v1/organizations/{id}/sign-in-rules` | Ler, definir e apagar as regras de login da organização |
| `GET /api/v1/organizations/{id}/scim`, `PUT /api/v1/organizations/{id}/scim`, `DELETE /api/v1/organizations/{id}/scim` | Ler, definir e apagar as [configurações SCIM](admin-api#scim-settings) da organização |
| `POST /api/v1/organizations/backfill` | Transformar os valores legados de `OrganizationId` em organizações |
| `GET /api/v1/profile/{userId}/organizations` | As organizações às quais um usuário pertence |
| `POST /api/v1/profile/invite`, `POST /api/v1/profile/{userId}/resend-invite` | Convidar alguém por e-mail, reenviar o convite |

Com os armazenamentos SQL, DynamoDB e Azure Table da biblioteca, uma atualização que coincida com a eliminação da organização responde `404 organization_not_found`: não volta a escrever a organização.

Uma organização eliminada enquanto alguém está a ser adicionado a ela não fica com ninguém. A API de membros, um convite, uma criação SCIM, a associação automática, a própria ligação SSO da organização e o preenchimento retroativo (backfill) leem cada um a organização de novo depois de a linha ser escrita, e retiram a linha quando a organização desapareceu. A API de membros e um convite respondem então `404 organization_not_found`, e o convite remove a conta que criou. O diretório de uma organização responde `404`. Quando a associação automática estava a juntar alguém, o pedido é respondido como para uma organização que não existe. A criação SCIM de um token com âmbito de cliente cria a conta na mesma, sem a organização. O backfill não conta a associação. Um início de sessão através da própria ligação da organização conclui-se, mas a sessão fica vinculada a essa organização: a autorização recusa-a com `access_denied`, como em qualquer sessão cuja organização da ligação já não existe. O mesmo vale para uma ligação que ainda indique uma organização eliminada antes, o que também não deixa nenhuma associação.

Uma falha responde `{ "error": "<code>", "error_description": "..." }` com `400` (entrada inválida), `404` (não encontrado), `409` (conflito) ou `502` (`invite_email_failed`). Uma organização é um único item armazenado, com domínios, metadados e marca incluídos, pelo que uma maior do que o provedor de armazenamento comporta (no Azure Tables, 64 KiB numa propriedade ou 1 MiB no total; no DynamoDB, 400 KB) é `400 organization_too_large`.

## Verificação de domínios {#domain-verification}

`POST /api/v1/organizations/{id}/domains` com `{ "domain": "acme.com" }` reivindica o domínio, não verificado, e responde `201` com o registro a publicar: `recordName` (`_authagonal-org.acme.com`) e `recordValue` (`authagonal-org-verify=<token>`). O token tem 256 bits aleatórios, um por reivindicação. Publique um registro TXT com esse nome e exatamente esse valor e depois chame `POST /api/v1/organizations/{id}/domains/acme.com/verify`.

Uma correspondência define `VerifiedAt` e grava `organization.domain_verified`. Uma falha é `409 verification_failed`, nunca um `200` com `verified: false`, e sua descrição detalha o nome e o valor do registro a publicar e o que foi encontrado. Verificar um domínio já verificado o devolve inalterado, a menos que ele tenha expirado: nesse caso o registro é consultado de novo, e uma correspondência anula a expiração e grava `organization.domain_recovered`. Um domínio pertence a no máximo uma organização, verificado ou não (`domain_taken`). Remover um domínio impede futuras adesões automáticas e não expulsa ninguém.

A leitura do DNS passa por `ITxtResolver` (`Authagonal.Core.Services`): `ResolveTxtAsync(name, ct)` devolve os valores TXT publicados em um nome, uma lista vazia quando os servidores do nome respondem que não há nenhum, e lança uma exceção quando a consulta falha (informada como `verification_failed`; o texto da exceção nunca é devolvido). O padrão lê o DNS real por meio do DnsClient e une as cadeias de caracteres de um registro em um único valor. É registrado com `TryAdd`, portanto um resolvedor que você registre antes de `AddAuthagonal()` (um interno, DNS sobre HTTPS) prevalece. Um resolvedor seu não pode ter cache: cada chamada tem de perguntar ao DNS, ou um registro já removido continua a ser encontrado.

### Nova verificação de um domínio verificado {#re-checking-a-verified-domain}

Um domínio pode mudar de mãos, por isso a prova não vale para sempre. Cerca de uma vez por dia, o servidor consulta de novo o registro de cada domínio verificado. Um domínio está são enquanto não estiver ausente nem expirado. Os domínios sãos de uma organização que não têm um `lastConfirmedAt` próprio (ver abaixo) são consultados em conjunto: quando chega a vez de um deles, todos são consultados na mesma execução. A vez de um domínio são que o tem conta-se a partir dessa data, e não chama a vez de nenhum outro. A vez de um domínio ausente ou expirado conta-se a partir da sua própria última ausência. Uma consulta termina de uma destas três formas:

- **Encontrado**: o registro está lá com o token da reivindicação. Nada é escrito num domínio são sem data própria: terminadas as consultas da organização, uma única escrita define o seu `DomainsCheckedAt` com a hora em que começaram, pelo que um dia de verificações sãs é uma escrita para a organização, por muitos domínios que tenha. Um domínio são cuja verificação não foi concluída (uma consulta falhada que não foi contada, ou um armazenamento que falhou) não retém essa escrita: a escrita dá-lhe um `LastConfirmedAt` próprio, a data que mostrava antes, e ele é consultado de novo sozinho quando chega a sua vez a partir dessa data, em regra na execução seguinte. Quando a linha da organização não tem espaço para essas datas, `DomainsCheckedAt` é escrito sem elas, e tal domínio passa a constar como confirmado na hora da execução. Quando mais de dez verificações de uma organização não foram concluídas, é o resolvedor ou o armazenamento que está a falhar: nada é escrito, e a execução seguinte volta a consultá-los a todos. Também nada é escrito quando nenhum registro foi encontrado, com uma exceção: quando todas as verificações foram concluídas e uma ausência não encontrou espaço na linha da organização, `DomainsCheckedAt` é escrito mesmo assim, para que, desses domínios, os que não têm um `lastConfirmedAt` próprio não voltem a ser consultados em cada varredura. Quando todos os domínios sãos trazem uma data própria, esta escrita não é feita. Um domínio que estava ausente ou expirado tem as ausências apagadas e recebe um `LastConfirmedAt`, que desaparece na próxima escrita de `DomainsCheckedAt` cuja execução encontre o seu registro. Uma execução que só consulta domínios com data própria, numa organização que também tem domínios sãos sem ela, deixa `DomainsCheckedAt` como está e data os que encontrou.
- **Ausente**: o DNS responde que o nome não existe, que não tem registro TXT ou que nenhum dos registros contém o token. Uma consulta que falha também pode contar como ausência (ver abaixo). A primeira ausência define `FirstMissedAt` e guarda também na reivindicação, em `LastConfirmedAt`, quando o registro foi encontrado pela última vez (se o registro da organização tiver espaço para isso); `MissedChecks` conta as ausências. O domínio **expira** (`LapsedAt`) quando o registro esteve ausente durante todo o período de carência, 7 dias por padrão, e pelo menos três verificações não o encontraram. O período de tolerância é medido desde `FirstMissedAt` até uma verificação posterior que também não encontre o registro, e apenas entre verificações não mais afastadas do que o período de tolerância, ou do que o dobro de `IntervalHours` quando este é mais longo: se a última falha for mais antiga do que isso, `FirstMissedAt` e `MissedChecks` recomeçam. Assim, quando as verificações de um domínio ficam mais afastadas do que ambos, porque cada execução abrange poucas para o número de domínios, nada expira: aumente `Organizations:DomainRecheck:MaxLookupsPerRun` ou o período de tolerância. Com a varredura por padrão e consultas suficientes por execução, um domínio cujo registro continua ausente expira dentro do período de carência mais cerca de dois intervalos, e uma varredura por cada verificação, desde a primeira ausência; três verificações têm de não o encontrar, por mais curto que seja o período de carência. Com `GraceDays` `0`, três falhas fazem o domínio expirar, por mais afastadas que estejam.
- **Falha**: tempo esgotado, `SERVFAIL`, `REFUSED`, nenhum resolvedor, um encaminhamento (referral) ou qualquer outra coisa que nada diga sobre o nome. O servidor consulta então um nome de controle, `Organizations:DomainRecheck:ControlName` (`example.com` por padrão), que nenhum requerente controla. Se o nome de controle for respondido, o DNS do servidor funciona e só o nome deste domínio falha: a verificação conta como ausência, com o mesmo período de carência e as mesmas linhas de auditoria. Se a consulta de controle também falhar, nada muda e o domínio continua pendente, por isso uma execução posterior volta a verificá-lo. Isto não tem limite de tempo: enquanto o nome de controle não puder ser respondido, uma consulta falhada nunca é contada e nenhum domínio expira por causa dela, por mais que dure, e cada execução regista um aviso para cada domínio nesta situação. Assim, um servidor que não consegue fazer consultas DNS nunca faz um domínio expirar, e o detentor de um domínio não consegue manter viva uma prova antiga fazendo a consulta falhar. Este último ponto só vale se o resolvedor em algum momento deixar de servir um registro expirado: um resolvedor configurado para servir registros expirados sem limite continua a responder com o registro antigo quando a consulta falha, e o registro é então encontrado.

Com um domínio expirado, já ninguém entra automaticamente na organização pelo seu endereço, e o diretório da organização não adiciona ninguém de novo cujo `userName` esteja nele ou num dos seus subdomínios (um subdomínio verificado por si próprio é julgado pela sua própria reivindicação). Um `POST` não aplica essa regra ao endereço em `emails`: uma conta que ele cria com um endereço num domínio expirado, ou fora dos domínios verificados da organização, fica com esse endereço por confirmar, a não ser que uma aplicação de aprovisionamento responda `emailVerified`. Já um `PUT` ou `PATCH` com `active: true`, para quem não seja já um membro ativo ou suspenso, aplica-a também ao endereço atual da conta (veja [SCIM](scim#organization-scoped-scim)). As ligações OIDC e SAML da própria organização continuam a adicionar membros como antes, quer as regras de login as fixem a um inquilino ou domínio alojado, quer não. A organização mantém o que tem: continua a deter o domínio, de modo que nenhuma outra pode reivindicá-lo, `VerifiedAt` permanece, e a expiração por si só não retira nada aos membros existentes: as suas sessões e associações mantêm-se (os dois parágrafos seguintes dizem o que uma mudança de endereço ou um login posteriores ainda podem encontrar). Publicar o registro de novo anula a expiração na verificação seguinte, ou de imediato com `POST /api/v1/organizations/{id}/domains/{domain}/verify`. O token SCIM da organização recusa adicionar, por um `POST` ou por `active: true`, um utilizador cujo `userName` esteja no domínio e que não seja já um membro ativo ou suspenso, não traz uma conta de outro lugar por um endereço desse domínio e não confirma esse endereço. Um membro que o diretório ainda não nomeou fica ligado a ele. As [regras de login](#sign-in-rules) do domínio continuam a aplicar-se.

Um diretório que passa um membro para outro endereço no domínio expirado (um novo email, ou um novo `userName` quando o antigo era o email) deixa esse endereço por confirmar, porque nada o avaliza, mesmo que o antigo estivesse confirmado. Como depois de qualquer [mudança de endereço](scim#a-change-of-address) feita por um diretório, nada do que a conta tinha a abre até o novo endereço ser comprovado: o login com palavra-passe responde `403 address_changed`. Um login da empresa que a conta já tem pode comprová-lo, e o endereço fica por confirmar. Quando o servidor exige um endereço confirmado para iniciar sessão, como faz por predefinição, o login com palavra-passe responde então `403 email_not_confirmed` até o endereço ser confirmado, o que faz uma ligação de reposição de palavra-passe enviada para ele. Um primeiro login com um login que a conta não tinha trata-a como uma que nunca confirmou o email: os seus métodos de login [recomeçam do zero](self-service-sso#adopting-an-account-that-never-confirmed-its-email).

A ligação SSO da própria organização deixa de adotar, com base num domínio expirado, [uma conta que pertence a outra organização](self-service-sso#an-account-that-belongs-to-another-organization). Por isso, um membro de duas organizações cujo subject OIDC ou NameID SAML mude é recusado pela ligação desta organização enquanto o domínio está expirado e admitido enquanto está verificado. Isto atinge também os membros da própria organização: um membro ativo que também pertence a outra organização e que ainda não iniciou sessão através da ligação é recusado com `access_denied`. Quando uma [regra de login](#sign-in-rules) do domínio só permite essa ligação, o login com palavra-passe e a reposição da palavra-passe também são recusados, pelo que não consegue entrar até o registro ser novamente encontrado ou um administrador ligar a conta ([`POST /api/v1/profile/{userId}/identities`](admin-api)). Um membro assim cujo endereço o seu diretório mudou é recusado também com um login que a conta já tem, até o endereço ser [comprovado](scim#a-change-of-address) de outra forma. Um `PUT` ou `PATCH` do seu diretório que ative alguém cuja criação nunca terminou é recusado como uma criação, com `400 invalidValue`.

**Limitação conhecida.** Nos armazenamentos DynamoDB e Azure Table, uma organização é um único item com um limite de tamanho. Uma guardada tão perto desse limite que nem a forma mais pequena de uma ausência cabe (ver abaixo) não regista qualquer ausência e não expira: cada execução que consulta um domínio assim regista um aviso de que não há espaço. Reduza a organização e uma execução posterior regista-a.

O token é público enquanto o registro está publicado; é um limite de qualquer prova por DNS. Um detentor posterior do domínio que o tenha anotado pode publicá-lo de novo: o registro é então encontrado, o que também anula uma expiração. Remover o domínio da organização encerra a reivindicação de vez, porque reivindicá-lo de novo gera um token novo. Um resolvedor recursivo também pode continuar a responder a partir do seu cache até terminar o TTL do registro, pelo que um registro removido ainda pode ser encontrado durante esse tempo. Um resolvedor configurado para servir registros expirados também responde além do TTL e, sem um limite para isso, um registro antigo pode continuar a ser encontrado para sempre: o resolvedor que o servidor usa tem de o limitar.

A primeira ausência e a expiração são registadas como aviso e auditadas (`organization.domain_missed`, `organization.domain_lapsed`), e `organization.domain_recovered` é gravado quando o registro volta a ser encontrado. A API de administração devolve do domínio `lastConfirmedAt`, `firstMissedAt`, `lastMissedAt`, `missedChecks` e `lapsedAt`, e o `domainsCheckedAt` da organização. `lastConfirmedAt` é quando o registro foi encontrado pela última vez. Uma data que a própria reivindicação traz é o que o diz, diga o que disser `domainsCheckedAt`; um domínio são que não traz nenhuma mostra o `domainsCheckedAt` da organização ou, se for posterior, o seu `verifiedAt`. Uma reivindicação que um administrador criou com `"verified": true` não tem token de verificação, nunca é consultada e mostra `null`. `verified` continua `true` num domínio expirado. Cada verificação que não pôde ser concluída é registada como aviso, com a organização do domínio e quando este foi confirmado pela última vez. Um registro encontrado não ocupa espaço no registro da organização, mas registrar uma ausência ocupa. Uma ausência ou uma expiração que não cabe é tentada mais uma vez na sua forma mais pequena: uma ausência sem `lastConfirmedAt`, e uma expiração só como `lapsedAt` e `lastMissedAt`, sem `firstMissedAt`, `missedChecks` nem `lastConfirmedAt`. Essa expiração ocupa menos do que a ausência registrada antes, pelo que um domínio cuja ausência foi registrada tem espaço para expirar. Quando nem a forma mais pequena de uma ausência cabe, ela não é registrada e o domínio não expira enquanto não houver espaço. O seu `lastConfirmedAt` fica na data própria quando a reivindicação traz uma; quando não traz nenhuma, continua a ler-se como confirmado no `domainsCheckedAt` da organização, embora o seu registro não tenha sido encontrado. Cada execução avisa, pelo nome, de até dez domínios de uma organização cuja ausência não conseguiu registrar, e depois diz quantos mais há. Quando não há espaço sequer para `DomainsCheckedAt`, um aviso diz isso e os domínios são consultados de novo em cada execução. Remova os domínios que já não são necessários. Uma edição de um administrador guarda a organização tal como a leu, pelo que uma feita enquanto uma verificação ou um `verify` era registrado pode desfazer o que acabava de ser registrado: o resultado de uma verificação é registrado de novo pela verificação seguinte. Um primeiro `verify` que uma edição desfez deixa a reivindicação por verificar, e nenhuma verificação olha para uma reivindicação por verificar: chame `verify` de novo.

Só é verificada de novo uma reivindicação que tenha `VerifiedAt` e também `VerificationToken`. Se um host definiu `VerifiedAt` por conta própria numa reivindicação que tem token, ela é verificada como qualquer outra: apague o token ou desligue a nova verificação. Nos armazenamentos SQL, DynamoDB e Azure Table, uma linha de organização que não pode ser lida é ignorada e registada, e os seus domínios não voltam a ser verificados até que seja reparada.

**Depois de atualizar.** A nova verificação vem ligada por padrão. Uma reivindicação verificada por uma versão anterior conta como confirmada pela última vez no seu `VerifiedAt`, por isso é consultada pouco depois do primeiro arranque. Se o seu registro TXT foi eliminado entretanto, o domínio deixa de admitir novos membros automaticamente cerca de uma semana depois. Para o restaurar, publique o registro de novo (a API de administração indica `recordName` e `recordValue` do domínio). Para desligar a nova verificação, defina `Organizations:DomainRecheck:Enabled` como `false`; um domínio que já expirou continua expirado até ser verificado de novo. As restantes definições estão em [Configuração](configuration#verified-domain-re-check).

**Quem a executa.** `AddAuthagonal` executa a nova verificação como serviço alojado no líder do cluster. Um host construído sobre `AddAuthagonalCore`, por exemplo multi-inquilino, não recebe o serviço: chame `OrganizationOperations.RevalidateDomainsAsync(options, cursor, ct)` num só nó, no âmbito de cada inquilino, devolvendo o `NextCursor` desse inquilino na chamada seguinte.

Se o resolvedor do servidor responde que um nome não existe quando apenas não o serve (DNS com horizonte dividido ou com filtragem), isso conta como ausência: registre o seu próprio `ITxtResolver` ou desligue a nova verificação. O nome de controle tem de ser um que falhe sempre que o servidor não consiga chegar ao DNS onde estão os domínios reivindicados. Altere `Organizations:DomainRecheck:ControlName` apenas quando o resolvedor do servidor responder pelos domínios reivindicados e não por `example.com`. Um nome que só um resolvedor interno serve seria respondido enquanto todos os domínios públicos falham, e esses domínios expirariam.

Durante uma atualização gradual, um nó antigo que grava uma organização perde os campos novos. O período de carência recomeça então, e um domínio expirado admite membros até expirar de novo. Os nós antigos ignoram a expiração.

**Verificado sem prova de DNS.** Um host que já tem a própria prova de um domínio, ou que traz domínios verificados de outro sistema, pula o registro TXT: `POST /api/v1/organizations/{id}/domains` com `{ "domain": "acme.com", "verified": true }` registra a reivindicação como verificada na hora, seja uma reivindicação nova ou uma não verificada que já existia, e define `VerifiedAt`. O domínio de outra organização continua dando `409 domain_taken`, e sem o indicador uma reivindicação continua não verificada. A linha de auditoria é `organization.domain_added` (reivindicação nova) ou `organization.domain_verified` (reivindicação existente); o detalhe termina em `proof=none`. A reivindicação não guarda nenhum token de verificação: não há registro a publicar e a nova verificação não mexe nela. Uma reivindicação já verificada mantém o seu token e continua sendo verificada, e `"verified": true` não levanta uma expiração. Em uma reivindicação sem token, `recordValue` é uma cadeia vazia; `verify` em uma reivindicação assim, não verificada ou expirada, primeiro atribui-lhe um token e responde `409 verification_failed` com o registro a publicar.

### O que significa um domínio verificado para o início de sessão único {#what-a-verified-domain-means-for-single-sign-on}

Um domínio verificado pertence à respetiva organização. Uma ligação SSO que pertença a **outra** organização
não pode adotar uma conta nesse domínio nem criar uma. Uma ligação ao nível do inquilino cujos `AllowedDomains`
indicam o domínio adota uma conta existente e cria uma confirmada. Uma ligação ao nível do inquilino sem
`AllowedDomains` não adota nenhuma conta nesse domínio, e cria um utilizador desconhecido com o email por confirmar.
Uma conta já associada a um sujeito a montante não é avaliada de novo, a menos que uma [mudança de endereço](scim#a-change-of-address) feita por um diretório não esteja comprovada. A regra completa está em
[Domínios que uma organização verificou](self-service-sso#domains-an-organization-has-verified).

Um domínio que nenhuma organização verificou não está protegido: reivindicá-lo sem o verificar não altera nada
quanto às ligações que podem falar por ele. Ainda assim, a ligação própria de uma organização não adota aí
[uma conta que pertença a outra organização](self-service-sso#an-account-that-belongs-to-another-organization).

## Backfill {#backfill}

Antes das organizações, `AuthUser.OrganizationId` era texto livre. `POST /api/v1/organizations/backfill` agrupa os usuários por essa cadeia exata e cria uma organização para cada valor distinto, com uma associação `active` (sem papéis) para cada usuário. O slug é o valor em minúsculas com cada sequência de outros caracteres reduzida a um hífen (`-2`, `-3` e assim por diante em caso de colisão), o nome de exibição é o próprio valor e a organização é marcada com a chave de metadados `legacyOrganizationId`. O corpo é `{ "dryRun": true }`; **uma execução de teste é o padrão**, inclusive sem corpo algum, e não grava nada.

Executá-lo de novo é idempotente: uma organização já marcada para um valor é reutilizada, mesmo após uma renomeação, e um usuário que já tem uma associação é contado em `usersSkipped`. A resposta inclui `dryRun`, `organizationsCreated`, `membershipsCreated`, `usersSkipped`, `organizations` (as primeiras 50, cada uma com `legacyValue`, `slug` e `users`) e `truncated`. Uma execução examina no máximo 50.000 usuários; `truncated: true` significa que é preciso executá-la de novo. Uma execução real grava `organization.backfill`.

## Convidar pessoas {#inviting-people}

`POST /api/v1/profile/invite` aceita `email` (obrigatório), `firstName`, `lastName`, `locale`, `organizationId` e `organizationRoles`. Ele cria a conta imediatamente, não confirmada e sem senha utilizável, e envia um link por e-mail; a resposta é `200` com `{ "userId", "email" }`. Com `organizationId`, também grava uma associação `invited` com os papéis, `InvitedByUserId` (o administrador que chama) e `InvitedAt`, e o e-mail nomeia a organização e usa a marca dela ([Personalização de marca](branding#organisation-branding-in-invitation-emails)). Tudo o que diz respeito à organização é verificado antes de a conta existir, de modo que um convite recusado não deixa um usuário órfão. Somente contas novas podem ser convidadas: um endereço existente é `409 user_already_exists`, e um usuário existente é adicionado por `POST /api/v1/organizations/{id}/members`.

O link carrega um grant `password_reset` de uso único, com sete dias de vida, que o `POST /api/auth/reset-password` existente resgata; não há um segundo endpoint de resgate. Definir a senha confirma o endereço e dispara `IAuthHook.OnEmailConfirmedAsync`, e o hook de ativação da própria biblioteca muda para `active` cada associação `invited` do usuário (mantendo os papéis, quem convidou e o horário do convite, e definindo `JoinedAt`) e grava `organization.member.joined`, com o novo membro como ator. Uma linha `suspended` ou `active` não é tocada, uma falha do armazenamento é registrada e nunca faz a confirmação falhar, e o hook é idempotente. Ele roda onde quer que a biblioteca dispare `OnEmailConfirmedAsync`, quaisquer que sejam os hooks que o seu host registre.

`POST /api/v1/profile/{userId}/resend-invite` gera um link novo e o envia: `404 user_not_found`, `400 already_accepted` depois que o endereço é confirmado (use uma redefinição de senha, cujo e-mail só é enviado a uma conta que tem senha) e `502 invite_email_failed` quando o envio lança uma exceção. Uma conta cujo [endereço um diretório mudou](scim#a-change-of-address) não conta como confirmada nem como aceite até o novo endereço ser comprovado: o link é enviado e o que a conta tinha é removido primeiro. Quando nenhuma palavra-passe permite iniciar sessão no novo endereço porque o seu domínio está encaminhado para uma ligação, a resposta é antes `409 address_confirmation_required`, e nada é removido: [confirme o endereço](scim#what-an-administrator-can-do). Toda conta que ainda não está confirmada recebe a mesma resposta quando uma [regra de login](#sign-in-rules) no domínio do seu endereço exclui a palavra-passe, uma vez que o link define uma palavra-passe e isso é aí recusado: nada é removido e nada é enviado por correio. O primeiro convite é mais tolerante: um envio com falha é registrado, e o usuário e o link existem, porque o convite pode ser reenviado. Um convite reenviado nomeia a organização quando o usuário tem exatamente uma associação `invited`. **Verifique antes de reenviar para um endereço que nunca foi confirmado:** a menos que haja uma aceitação registada na conta para o endereço que tem agora, o reenvio remove primeiro a palavra-passe, os inícios de sessão externos, os segundos fatores, as sessões e os grants, exceto as ligações de palavra-passe e de convite já enviadas, e a pessoa volta a configurá-los através da ligação nova. Uma aceitação é registada para um só endereço, como um resumo (digest) dele, e só conta enquanto a conta tiver esse endereço: uma conta mudada para outro endereço tem de aceitar de novo, e uma que volta ao anterior só é novamente reconhecida se entretanto nada tiver sido registado para outro endereço, pois uma conta guarda um único registo deste tipo. É registada quando se segue uma ligação de confirmação ou de palavra-passe enviada por e-mail (aceitar um convite segue uma), quando um administrador confirma o endereço (`POST /api/v1/profile/confirm-email`, ou `emailConfirmed: true` em `PUT /api/v1/profile`), num início de sessão através de uma ligação de confiança para o endereço que a conta tem (quando o início de sessão afirma esse endereço, o fornecedor não diz `email_verified: false` e o domínio não está encaminhado para outra ligação), e quando um endereço confirmado perde esse estado: por `emailConfirmed: false`, por uma mudança de nome feita por um diretório, ou por uma importação ou migração. Acrescentar alguém a uma organização, ou tornar uma associação ativa, nada diz sobre o endereço e nada regista. Um reenvio que encontra, feito enquanto decorria, um tal registo ou o endereço confirmado responde `already_accepted` e não envia nada. Quem aceitar depois da última escrita do reenvio na conta mantém aquilo com que aceitou, e o email é enviado na mesma. Uma remoção já começada é levada até ao fim: uma palavra-passe definida ao seguir uma ligação enviada por e-mail é mantida, ao passo que um início de sessão que regista a sua aceitação depois de apagada a palavra-passe e antes de retirados os acessos externos fica sem ambos, e voltar a enviar o convite envia então uma ligação e não remove nada. Nenhuma versão anterior escreveu este registo, pelo que uma conta de uma versão anterior ainda por confirmar não o tem: o reenvio recomeça-a do zero e a pessoa volta a aceitar a partir do e-mail. Isso inclui quem foi convidado na v0.32.0 e aceitou apenas iniciando sessão através da ligação OIDC ou SAML da sua organização, sem nunca seguir a ligação enviada, salvo se um início de sessão posterior à atualização tiver registado o seu endereço como descrito acima (iniciar sessão não regista nada quando a ligação não é de confiança para ele ou o fornecedor afirma outro endereço); uma conta que aceitou pela ligação e cujo endereço um administrador marcou depois como não confirmado; e uma conta importada ou criada por um administrador e nunca confirmada, mesmo que usada diariamente. Para que uma conta assim mantenha o que tem, não reenvie primeiro: peça a um administrador que marque o endereço como confirmado com `emailConfirmed: true` em `PUT /api/v1/profile`. Quando um diretório mudou o endereço, o mesmo pedido tem também de enviar o novo endereço como `email`. Um reenvio passa então a responder `already_accepted` e não remove nada. Se a conta tiver palavra-passe e nenhuma [regra de login](#sign-in-rules) do domínio do endereço a proibir, a pessoa pode, em alternativa, repô-la, e a ligação regista a aceitação (numa conta cujo endereço alterado não está comprovado, uma reposição remove o que a conta tem); caso contrário, não é enviado nada. Uma ligação de convite já enviada continua utilizável enquanto a conta tiver o endereço para o qual foi enviada.

O e-mail passa por `IEmailService.SendUserInviteEmailAsync(toEmail, tenantName, acceptUrl, locale, ct, organization)`, um membro de interface com implementação padrão cujo corpo envia o e-mail de redefinição de senha com o link de aceitação, de modo que um host com o próprio `IEmailService` continua entregando um link que funciona; sobrescreva-o para enviar um convite próprio. O remetente integrado redige o convite no idioma do administrador que convida quando a biblioteca o inclui (o primeiro `Accept-Language` que reconhece, senão o `locale` da requisição), senão no do convidado e, senão, em inglês.

`IInviteLinkBuilder` (`Authagonal.Core.Services`) decide para onde o link aponta: `Task<string> BuildAcceptUrlAsync(string token, Organization? organization, CancellationToken ct = default)`. O padrão devolve `{issuer}/accept-invite?p=<token>`, com `&organization=<slug>` para um convite a uma organização, ambos com escape. Registre o seu antes de `AddAuthagonal()` (adicionado com `TryAdd`) para servir a página em outro lugar, como o domínio próprio de uma organização; o convite e o reenvio constroem todos os links por ele.

## A página de aceitação de convite {#the-accept-invite-page}

O aplicativo de login serve `/accept-invite` na raiz do host, fora do caminho base `/login`, e o fallback de SPA do servidor autônomo a serve. Ela lê o token de `p`, pede uma nova senha duas vezes, valida-a com a política de senhas e a envia para `/api/auth/reset-password`. Quando o link traz `organization`, a página nomeia essa organização: pelo nome de exibição, se os dados de inicialização do host (`getOrganization()`) trouxerem a mesma organização, e, caso contrário, pelo slug do link, que é o que o servidor autônomo mostra. Um link sem token mostra uma mensagem de «inválido ou expirado» e nenhum formulário; um token desconhecido ou expirado mostra a mesma mensagem quando a senha é enviada. Uma senha que o servidor rejeita (`weak_password`) mostra a mensagem do servidor. Os textos existem nos onze idiomas. Um host baseado no pacote npm importa `AcceptInvite` de `@authagonal/login` e o monta em `/accept-invite`.

## Chamar os serviços a partir do código {#calling-the-services-from-code}

Os endpoints são finos: `OrganizationOperations` e `UserInviteOperations` (`Authagonal.Server.Services`, registrados com escopo e `TryAdd`) detêm cada regra, cada código de erro e cada linha de auditoria, de modo que uma superfície própria do host (uma rota de portal, uma ferramenta) pode chamá-los e gravar as mesmas linhas. `OrganizationOperations` tem `ListPageAsync`, `GetAsync`, `CreateAsync`, `UpdateAsync`, `DeleteAsync`, `ListMembersPageAsync`, `AddMemberAsync`, `UpdateMemberAsync`, `RemoveMemberAsync`, `AddDomainAsync`, `VerifyDomainAsync`, `RemoveDomainAsync`, `ListUserOrganizationsAsync` e `BackfillAsync`; `UserInviteOperations` tem `InviteAsync` e `ResendInviteAsync`. `OrganizationScimOperations` tem `GetSettingsAsync`, `SetSettingsAsync` e `ClearSettingsAsync`. Eles recebem o ator de auditoria como cadeia e nenhum tipo HTTP, e quem pode chamá-los (quem pode convidar para uma organização, com que frequência um convite pode ser reenviado) é política do host.

Cada um devolve `OperationResult<T>`: `Outcome` (`Ok`, `Invalid`, `NotFound`, `Conflict` ou `Failed`), `Value`, `Error` (o código), `Message`, `Fields` e `Succeeded`. A API de administração mapeia os resultados para `400`, `404`, `409` e `502`. Uma listagem devolve `ResultPage<T>` (`Items` e `NextCursor`). `ListUserOrganizationsAsync` e `BackfillAsync` devolvem o valor diretamente.

## Regras de login {#sign-in-rules}

Uma organização pode definir por quais métodos de login seus membros podem entrar. A regra é `Organization.SignInRules`; ela é definida por HTTP ([API de administração](admin-api#sign-in-rules)) e armazenada com a organização em cada armazenamento. Nulo significa sem regra: qualquer método que o host ofereça é permitido, como antes de a propriedade existir, e uma linha gravada antes é lida como nula. Um host que não define regra nem informa `registrationDomains` não vê nenhuma resposta mudar.

```json
{
  "methods": ["password", "entra"],
  "tenantPins": { "entra": ["a-tenant-guid"] },
  "hostedDomainPins": ["google"]
}
```

- `methods` lista o que é permitido: `password`, `passkey` ou o id de uma conexão OIDC ou SAML, no nível do locatário ou própria da organização. Os logins Microsoft, Google e Apple do host são conexões OIDC, então são nomeados com os ids que o host lhes deu (`entra` e `google` acima são apenas exemplos). É necessário pelo menos um.
- `tenantPins` associa a uma conexão OIDC de `methods` os ids de locatário do Entra que ela admite: um login por essa conexão só tem êxito se o `tid` do id_token for um deles (sem diferenciar maiúsculas de minúsculas). Os locatários são informados na regra e nunca consultados.
- `hostedDomainPins` lista conexões OIDC de `methods` que só admitem um id_token cujo `hd` seja um dos domínios verificados da organização. Uma conta Google pessoal não traz `hd` e é recusada.

Um pin lê uma declaração do id_token, então só uma conexão OIDC pode ter um: um pin em uma conexão SAML dá `400 invalid_pin`. Mover uma ligação para outra organização retira-a, na prática, da regra da primeira, e os inícios de sessão através dela são recusados para os endereços dessa organização, por isso coloque primeiro uma nova regra.

### Qual regra vale para um endereço {#which-rule-holds-an-address}

Um endereço fica sob a regra da organização cujo domínio **verificado** é a correspondência mais longa com o domínio do endereço, percorrendo os rótulos da direita para a esquerda: `p@eng.acme.com` fica sob um `eng.acme.com` verificado antes de um `acme.com` verificado. Só participa uma organização que tem regra, um domínio não verificado não cobre ninguém, e uma regra vale esteja a organização habilitada ou não. Um endereço sem regra não tem restrições.

Cada processo mantém um instantâneo das regras e dos domínios verificados das organizações e o reconstrói quando passa de `Cache:SignInRulesCacheSeconds` (padrão `30`, veja [Configuração](configuration)); entre duas reconstruções, um login não lê o armazenamento de organizações. Uma gravação deste processo em uma organização descarta o instantâneo na hora; a mudança de outra instância aparece dentro desse tempo. Uma reconstrução que falha faz falhar o login que precisava dela, em vez de julgá-lo sem nenhuma regra.

### O que diz uma recusa {#what-a-refusal-says}

Um método que a regra não permite é recusado com o código `sign_in_method_not_allowed` e uma `error_description` que nomeia os métodos permitidos pelo nome de exibição: "Your organization requires you to sign in with Acme Entra, a passkey or your email and password." (a resposta da API está em inglês). As conexões vêm primeiro, depois a passkey, depois a senha. Uma conexão que a regra permite, mas cujo token não vem do locatário ou do domínio hospedado fixado (ou não traz `tid` nem `hd`), é recusada com `sign_in_account_not_managed` e "Your organization requires you to sign in with your organization's Acme Entra account.". As respostas incluem `allowedMethods`, e o aplicativo de login mostra a própria tradução do código. Veja [API de autenticação](auth-api#sign-in-rule-refusals).

### Onde uma regra é aplicada {#where-a-rule-is-enforced}

| Porta de entrada | Conta como | Uma recusa é |
|---|---|---|
| `POST /api/auth/login` | `password` | `403`, depois da verificação `sso_required` e antes da da senha, de modo que uma senha errada recebe a mesma resposta que uma certa |
| `POST /api/auth/mfa/passwordless/complete` | `passkey` | `403`, depois da verificação `sso_required` |
| O callback OIDC | a conexão, com seus pins `tid` e `hd` | um redirecionamento com o erro, que chega ao aplicativo de login como `?error=<code>` (à própria aplicação após `idp_hint`, ou quando o login foi encaminhado para a conexão de uma organização), antes de criar um usuário just-in-time |
| O ACS do SAML | a conexão | o mesmo redirecionamento, antes de criar um usuário |
| `POST /api/auth/register` | `password` | `409 sso_required` para a conexão quando exatamente um método externo é permitido, senão `403` |
| `POST /api/auth/forgot-password`, `POST /api/auth/reset-password` | `password` | `403`, e nenhum e-mail é enviado |

A regra é encontrada pelo endereço do usuário armazenado quando há um, senão pelo endereço que o login traz; uma recusa não deixa nada: nem usuário, nem sessão. A redefinição de senha é verificada no resgate do token: um link de redefinição ou um convite enviado antes da regra é recusado depois dela, a senha não muda e o token não é gasto. Aceitar um convite passa pela redefinição de senha, então a regra também cobre os convidados.

Uma regra vale também para uma conta cujo [endereço alterado](scim#a-change-of-address) não está comprovado. Quando exclui a senha, nenhum link de redefinição é enviado e um início de sessão da empresa ou com passkey recusado diz `address_changed_contact_admin`: um login da empresa comprova o endereço, ou um administrador o confirma.

### Uma sessão é verificada de novo {#a-session-is-checked-again}

Uma sessão lembra como foi iniciada: seu cookie traz uma declaração `sign_in_method` (`password`, `passkey`, um id de conexão ou `urn:authagonal:admin-token` em um token emitido por um administrador; uma conexão cujo id é `password` ou `passkey` traz em vez disso `urn:authagonal:connection:password` ou `...:passkey`, que nenhuma lista de regra nomeia, por isso uma regra a recusa e ela nunca é contada como o método integrado) que nunca chega a nenhum token. A etapa de MFA que conclui um login mantém o método que conclui, então um login com senha terminado com TOTP continua sendo `password`. Um cookie anterior à declaração conta como a conexão do seu `upstream_connection_id`, se tiver, e senão como `password`.

- **Em `/connect/authorize`**, uma sessão de cookie cujo método a regra já não permite, ou cujo `tid` ou `hd` federado já não passa por um pin, é desconectada e tratada como não conectada: `login_required` com `prompt=none`, senão o aplicativo de login, com o endereço do usuário como `login_hint` quando a requisição não trazia nenhum. Uma sessão cujo método ainda passa não é tocada. Um host que serve authorize a partir de `Authagonal.Protocol` recebe a mesma resposta de `UserStoreOidcSubjectResolver.ResolveAsync`, que recusa com `OidcRejection.LoginRequired`.
- **No refresh**, `ResolveRefreshAsync` recusa com `OidcRejection.AccessDenied`; isso nega aquele refresh (`400 invalid_grant`) sem revogar a concessão, então a sessão volta quando a regra voltar a permitir o método da sessão. O método viaja na concessão como `OidcSubject.SignInMethod`, e o `tid` e o `hd` federados que os pins leem viajam ao lado dele como `OidcSubject.SignInTenantId` e `OidcSubject.SignInHostedDomain`, sem que nenhum deles chegue jamais a um token. Uma concessão de dispositivo herda os da sessão que a aprova.
- **Na aprovação do dispositivo** (`POST /api/auth/device/approve`), a sessão de cookie que aprova é verificada como em `/connect/authorize`: uma cujo método ou pins já não passam é desconectada e respondida com `401 not_authenticated`, como um chamador sem sessão, e o código de dispositivo continua não aprovado.
- **Um token emitido por um administrador** (`POST /api/v1/token`) é marcado como `urn:authagonal:admin-token` e fica isento: ninguém fez login, então não há o que verificar.

A troca de um código não é verificada de novo, porque um código é emitido por um authorize que acabou de verificar.

### Domínios de registro {#registration-domains}

Uma conexão OIDC ou SAML no nível do locatário pode informar `registrationDomains`, os domínios de e-mail cujos donos são encaminhados a ela no registro. Assim, uma política como "todos os funcionários desta empresa se registram pela conexão Microsoft" vira configuração (`["acme.com", "acme.co.uk"]`). Só vale no registro e depois das regras da organização: primeiro decide a regra de uma organização, e uma regra que permite senha deixa o endereço se registrar seja o que for que uma conexão diga. Um domínio listado cobre seus subdomínios, a correspondência mais longa vence e, ao contrário de `allowedDomains`, nunca recusa um login com senha. A resposta é o próprio `409 sso_required` do login, com uma `redirectUrl` que leva o endereço como `loginHint`. Uma conexão própria da organização não pode ter nenhum (`400 invalid_request`).

### A consulta sign-in-methods {#the-sign-in-methods-lookup}

`GET /api/auth/sign-in-methods?email=` é anônima e responde quais métodos um endereço pode usar, para que o aplicativo de login mostre só esses, com um aviso de que a organização limita como seus membros entram. Ela lê apenas o domínio do endereço e nunca diz se existe uma conta. Veja [API de autenticação](auth-api#sign-in-methods).

Os endpoints são igualmente enxutos aqui: `OrganizationSignInRulesOperations` tem `GetSignInRulesAsync`, `SetSignInRulesAsync` e `ClearSignInRulesAsync`, e `AddDomainAsync` aceita um `verified` opcional. `SignInRuleService` é o único lugar que toda porta de entrada consulta: `FindAsync`, `EvaluateAsync` e `EvaluateRegistrationAsync` julgam, e `GetSignInMethodsAsync` responde à consulta. Um host que grava organizações por outro caminho chama `Invalidate()` ou espera o instantâneo envelhecer.

## Ações de auditoria {#audit-actions}

Toda gravação passa por `IAuditLogger`, com o tipo de entidade `organization` (`user` nas duas últimas) e o subject do administrador que chama como ator (a [nova verificação](#re-checking-a-verified-domain) grava como `system:domain-recheck`).

| Ação | Gravada quando | Detalhe |
|---|---|---|
| `organization.created` | uma organização é criada | o slug |
| `organization.updated` | uma organização é atualizada | o slug |
| `organization.deleted` | uma organização é excluída | o slug |
| `organization.member.added` | um membro é adicionado | `user=<userId>` |
| `organization.member.updated` | o status ou os papéis de um membro mudam | `user=<userId>` |
| `organization.member.removed` | um membro é removido | `user=<userId>` |
| `organization.member.invited` | um convite cria a associação `invited` | `user=<userId>` |
| `organization.member.joined` | uma associação `invited` passa a `active` na confirmação do e-mail (o ator é o usuário) | `user=<userId>` |
| `organization.domain_added` | um domínio é reivindicado | `domain=<domain>` |
| `organization.domain_verified` | um domínio é comprovado | `domain=<domain>` |
| `organization.domain_missed` | o registro de um domínio verificado falta pela primeira vez | `domain=<domain>` |
| `organization.domain_lapsed` | um domínio expira e deixa de admitir membros automaticamente | `domain=<domain>` |
| `organization.domain_recovered` | a nova verificação encontra de novo um registro ausente, ou verificar anula uma expiração | `domain=<domain>` |
| `organization.domain_removed` | um domínio é liberado | `domain=<domain>` |
| `organization.sign_in_rules_set` | uma regra de login é definida | `methods=<ids> tenantPins=<n> hostedDomainPins=<n>` |
| `organization.sign_in_rules_cleared` | uma regra de login é apagada | o slug |
| `organization.scim_settings_set` | as definições SCIM são definidas | `externalTenants=<issuer/tenant,...> roleMap=<n> defaultRole=<role> groupRoles=<n>` |
| `organization.scim_settings_cleared` | as definições SCIM são apagadas | o slug |
| `scim.organization_member_added` | um diretório SCIM adiciona um membro | `<userId>` |
| `scim.organization_member_linked` | um diretório SCIM liga um membro | `<userId>` |
| `organization.backfill` | um backfill que não é execução de teste | `organizationsCreated=<n> membershipsCreated=<n>` |
| `user.invited` | alguém é convidado | o endereço com a parte local mascarada (`***@acme.com`) |
| `user.invite_resent` | um convite é reenviado | o mesmo |

As linhas acima passam por `AuditEntry` (`Authagonal.Core.Services`), que transporta a organização a que uma linha diz respeito como um campo próprio: `OrganizationId`. Ver [Linhas de auditoria por organização](#audit-rows-by-organization). As linhas `scim.` têm a credencial SCIM como ator, e o [SCIM com âmbito de organização](scim#audit-and-events) escreve outras.

### Linhas de auditoria por organização {#audit-rows-by-organization}

`IAuditLogger` tem um membro de interface por omissão, `LogAsync(AuditEntry entry, CancellationToken ct = default)`, que reencaminha sem alterações para o `LogAsync(actor, action, entityType, entityId, detail, ct)` de seis parâmetros. `AuditEntry` é `{ Actor, Action, EntityType, EntityId, Detail, OrganizationId }`. Cada linha que a biblioteca escreve sobre uma organização passa pelo novo membro com `OrganizationId` definido: as ações `organization.*` acima (incluindo `organization.member.invited` do convite e `organization.member.joined` da ativação), a linha `scim.organization_member_added` e as outras linhas do [SCIM com âmbito de organização](scim#audit-and-events), e as linhas das ligações SSO e dos tokens SCIM (`saml_connection.created`, `saml_connection.updated`, `saml_connection.deleted`, `oidc_connection.created`, `oidc_connection.updated`, `oidc_connection.deleted`, `scim_token.created` e `scim_token.revoked`) de uma ligação ou de um token associados a uma organização, cujo `OrganizationId` é nulo quando não o estão. Duas linhas não transportam nenhum: `organization.backfill`, que abrange muitas organizações, e `user.invited`, que diz respeito ao utilizador (a linha da própria organização é escrita na mesma chamada). `user.invite_resent` transporta o id da organização do convite pendente, e nenhum quando não há uma única organização pendente.

Um logger que substitua o membro pode guardar e ler linhas por organização; um que implemente apenas o método de seis parâmetros recebe cada linha exatamente como antes, pelo que um anfitrião que não altera nada não vê nada mudar. A biblioteca não guarda linhas de auditoria próprias, pelo que lê-las por organização cabe ao logger do anfitrião. Para o que a biblioteca guarda por si, ver [Ler os eventos de uma organização](#reading-an-organizations-events).

## Eventos de organização {#organization-events}

Um anfitrião que tenha de manter algo seu em sintonia com as organizações (lugares, faturação, uma cache de quem pode fazer o quê) pode fazer com que a biblioteca o informe de cada alteração. Cada alteração a uma organização, a uma das suas associações ou a um dos seus domínios é registada no armazenamento do próprio anfitrião e depois entregue a um recetor (sink) que o anfitrião regista, seja qual for a origem da alteração: a API de administração, um convite e a sua ativação, a associação automática, um início de sessão com âmbito de organização, o SCIM, a depuração de uma conta eliminada ou uma chamada do anfitrião a `OrganizationOperations` ou aos stores. Uma nova verificação que apenas anota quando um domínio foi encontrado ou faltou pela última vez não dispara nenhum evento; uma expiração, e o seu levantamento, são `organization.updated`.

**Os eventos estão desligados até um anfitrião os ativar.** Sem a chamada abaixo, nada é registado, decorado nem despachado, nenhuma tabela é criada e as organizações comportam-se como sempre.

### Ativar os eventos {#turning-events-on}

Implemente `IOrganizationEventSink` (`Authagonal.Core.Services`) e registe-o com `AddAuthagonalOrganizationEvents<TSink>`:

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

**A ordem das chamadas é importante.** Chame-o depois de `AddAuthagonal` (ou `AddAuthagonalCore`) e depois do registo do fornecedor de armazenamento. Decora os `IOrganizationStore` e `IOrganizationMembershipStore` registados nesse momento (o último registo de cada um, seja qual for o seu tempo de vida), pelo que um store registado depois da chamada não é capturado. Se algum dos dois stores não estiver registado, lança `InvalidOperationException` a indicar esta ordem, e também a lança se for chamado duas vezes. Regista o recetor com âmbito (scoped; um âmbito novo por passagem de despacho), as `OrganizationEventOptions` configuradas como singleton (a sua presença é como a rota de eventos e os restantes componentes sabem que os eventos estão ativados), o despachante como serviço alojado e um `IOrganizationEventStore` em memória apenas quando o fornecedor de armazenamento não registou nenhum; o store em memória perde os seus eventos com o processo, por isso use um fornecedor que os conserve (ver [Onde os eventos são guardados](#where-events-are-stored)).

**Os seus stores de organizações têm de funcionar fora de um pedido.** Os eventos destinam-se a um anfitrião cujos stores de organizações resolvem os mesmos dados fora de um pedido. O despachante resolve-os num âmbito em segundo plano sem pedido, pelo que stores que escolhem o seu inquilino a partir do pedido atual fariam com que as entradas fossem resolvidas no inquilino errado, ou em nenhum.

`OrganizationEventOptions` tem cinco definições, todas `TimeSpan` e todas positivas, não podendo `RetryMaxDelay` ser mais curta do que `RetryInitialDelay`:

| Definição | Predefinição | Significado |
|---|---|---|
| `PendingTimeout` | 30 segundos | A antiguidade que uma escrita anunciada mas nunca confirmada deve ter antes de o despachante a resolver a partir do estado atual do store |
| `PollInterval` | 2 segundos | Com que frequência o despachante procura trabalho |
| `RetryInitialDelay` | 1 segundo | A espera antes de um evento em que o recetor lançou uma exceção ser oferecido de novo; cada nova falha do mesmo evento duplica-a |
| `RetryMaxDelay` | 5 minutos | A espera mais longa entre tentativas com um evento |
| `Retention` | 30 dias | Durante quanto tempo um evento entregue é conservado, contado a partir do seu `OccurredAt`, antes de ser depurado; no mínimo 1 hora |

`PollInterval` pode ser no máximo 1 dia e as outras quatro no máximo 36500 dias; o registo recusa um valor mais longo, e uma `Retention` inferior a 1 hora.

### O evento {#the-event}

`OrganizationEvent` (`Authagonal.Core.Models`) transporta:

| Propriedade | Significado |
|---|---|
| `Id` | Único, e igual em cada nova entrega do mesmo evento |
| `Type` | Um dos dez tipos abaixo (as constantes de `OrganizationEventTypes`) |
| `OrganizationId` | A organização a que a alteração pertence. Sempre definido |
| `Version` | A versão do sujeito depois da alteração: estritamente crescente por sujeito, são permitidas lacunas. Um [restauro](backup-restore) fá-la recuar |
| `OccurredAt` | Quando o estado que o evento transporta foi relido do store depois da escrita |
| `Organization` | Os campos da organização, nos eventos `organization.*` e `organization.domain.*` |
| `Membership` | `UserId`, `Status`, `Roles` e `GroupRoles`, nos eventos `organization.member.*`. `EffectiveRoles()` dá as funções que contam |
| `Domain` | `Domain` e `VerifiedAt`, nos eventos `organization.domain.*` |

Um **sujeito** é uma organização (pelo seu id) ou uma associação (pelo id da organização e pelo id do utilizador). As versões contam-se por sujeito: os eventos da organização partilham um contador, e os de cada membro têm um próprio.

| `Type` | Acionado quando | Transporta |
|---|---|---|
| `organization.created` | uma organização é criada | `Organization` depois da alteração |
| `organization.updated` | um campo da organização muda, um domínio é adicionado, ou os campos de um domínio mudam (incluindo um `VerifiedAt` anulado ou recarimbado) | `Organization` depois da alteração |
| `organization.deleted` | uma organização é eliminada | `Organization` tal como era |
| `organization.member.invited` | uma associação passa a `invited` (a partir de inexistente, `active` ou `suspended`) | `Membership` depois da alteração |
| `organization.member.joined` | uma associação passa a `active` (a partir de inexistente, `invited` ou `suspended`) | `Membership` depois da alteração |
| `organization.member.suspended` | uma associação passa a `suspended` | `Membership` depois da alteração |
| `organization.member.removed` | uma associação é eliminada, ou um diretório a marca como `removed` | `Membership` tal como era antes da remoção |
| `organization.member.roles_changed` | o conjunto das funções que contam (`EffectiveRoles()`) muda e o estado não | `Membership` depois da alteração |
| `organization.domain.verified` | `VerifiedAt` de um domínio passa de nulo a definido, ou um domínio é adicionado já verificado (`organization.updated` também é disparado) | `Organization` depois da alteração e `Domain` como verificado |
| `organization.domain.removed` | um domínio é removido da organização | `Organization` depois da alteração e `Domain` tal como era (não há estado depois) |

Estes são os tipos de evento. Não são as ações de auditoria: `organization.domain_verified` é a linha de auditoria que a verificação de um domínio escreve, e `organization.domain.verified` é o evento.

O tipo que uma alteração aciona decide-se a partir do estado antes e depois de uma escrita no store. Uma alteração de estado que também altera funções aciona apenas o evento de estado, que transporta as novas funções. Uma escrita que não altera nada não aciona nada. A exceção: quando outra instância escreve a mesma organização ou associação enquanto uma escrita está em curso, essa escrita aciona um evento com o estado armazenado, mesmo que ela própria não tenha alterado nada, para que o evento da outra instância não fique como a última palavra. Uma escrita numa organização pode acionar `organization.updated` juntamente com eventos de domínio; uma escrita cujas únicas alterações são verificações ou remoções de domínios (e `UpdatedAt`) aciona apenas esses eventos de domínio; uma escrita que só altera `UpdatedAt` não aciona nada. Os domínios são emparelhados pelo nome, e `CreatedAt` e `UpdatedAt` são contabilidade que a comparação ignora.

### Garantias de entrega {#delivery-guarantees}

- **Registado antes da entrega.** O evento é escrito no store de eventos antes de o recetor ter conhecimento dele, e só é entregue depois de a própria alteração estar guardada. Uma escrita que falha, ou cujo processo morre a meio, não produz evento, a menos que o estado guardado tenha mesmo mudado: passado `PendingTimeout`, o despachante compara o estado atual da organização ou da associação com o seu estado antes da escrita e regista um evento se diferirem.
- **Pelo menos uma vez.** Um evento só é marcado como entregue depois de `DeliverAsync` regressar. Um recetor que lança uma exceção recebe o mesmo evento de novo após uma espera (`RetryInitialDelay`, duplicando até `RetryMaxDelay`), e os eventos seguintes esperam atrás dele. Nenhum é ignorado, pelo que nenhum se perde; o store conserva um evento entregue durante `Retention`.
- **Pela ordem de confirmação.** Os eventos são entregues um de cada vez pela ordem em que foram confirmados no store, por um único despachante. Com o clustering configurado, só o líder despacha. Sem ele, despacha cada instância, o que pode entregar um evento duas vezes e nunca perde nenhum.
- **Possivelmente entregue duas vezes.** Uma falha depois de o recetor ter aceitado um evento e antes de ele ser marcado como entregue, uma comutação por falha ou uma segunda instância entrega-o de novo, com o mesmo `Id`.

As escritas de escritores concorrentes sobre um sujeito recebem versões crescentes, e a versão mais alta transporta o estado guardado mais recente, seja qual for o evento que chegue primeiro a um consumidor.

### Aplicar os eventos num consumidor {#applying-events-in-a-consumer}

Trate `DeliverAsync` como idempotente. Ignore um evento cujo `Id` já aplicou, e conserve para cada sujeito o estado da `Version` mais alta aplicada; um evento com versão inferior ou igual para o mesmo sujeito é estado mais antigo e não altera nada. Assim o consumidor fica no estado mais recente quer um evento chegue duas vezes quer chegue fora de ordem. As versões podem saltar números e só crescem até ser restaurada uma cópia de segurança, por isso nunca espere por uma que falte.

**Um restauro faz recuar as versões.** Restaurar uma cópia de segurança repõe as versões, juntamente com os restantes dados, no que eram quando a cópia foi feita, pelo que as alterações seguintes são numeradas a partir daí e podem ser iguais ou inferiores à versão mais alta que tem guardada. Depois de um restauro, descarte as suas marcas de versão aplicada e volte a ler o estado atual das organizações e dos membros antes de aplicar mais eventos.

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

`TryAdvanceAsync` é aqui um método do próprio anfitrião: uma única comparação e troca atómicas da versão mais alta aplicada do sujeito. Uma remoção ou eliminação transporta o estado tal como era; aplique-a como uma eliminação e guarde a sua versão, para que um evento mais antigo do sujeito que chegue mais tarde não a desfaça.

### Onde os eventos são guardados {#where-events-are-stored}

Cada fornecedor guarda os eventos no seu próprio store, implementando `IOrganizationEventStore` (`Authagonal.Core.Stores`): Azure Table Storage em `Authagonal.AzureProvider`, DynamoDB em `Authagonal.AwsProvider`, e Postgres e SQLite em `Authagonal.SqlProvider`. O store guarda as entradas pendentes, um contador de versão por sujeito, os eventos confirmados com as suas marcas de entrega e uma sequência de confirmação comum a todo o store. O contador de versão é incrementado por uma única escrita atómica (uma atualização verificada por ETag no Azure, um `UpdateItem` com `ADD` no DynamoDB, uma única instrução `UPDATE` em SQL), e confirmar um evento é idempotente pelo seu `Id`.

**As suas tabelas só são criadas quando os eventos são ativados.** Cada fornecedor regista o seu store de eventos junto dos seus stores de organizações, mas cria as tabelas do store na primeira utilização, que só os decoradores e o despachante fazem. Um anfitrião que nunca chama `AddAuthagonalOrganizationEvents` não obtém nenhuma tabela nova, nenhum decorador e nenhum serviço alojado. Um anfitrião com um store próprio implementa a interface e regista-a como singleton antes da chamada.

### Ler os eventos de uma organização {#reading-an-organizations-events}

`GET /api/v1/organizations/{id}/events?cursor={cursor}&limit={limit}` responde com os eventos registados de uma organização, do mais recente para o mais antigo (o inverso da ordem em que foram confirmados, nunca ordenados por `OccurredAt` nem por `Version`), como `{ "items": [...], "nextCursor": "..." }`, paginados como [Listar membros](admin-api#list-members) e atrás da mesma autorização de administração. Responde `404` quando os eventos não estão ativados. Ver [API de administração](admin-api#list-organization-events). O `404` quando os eventos não estão ativados traz o erro `organization_events_not_enabled`. Os eventos de uma organização eliminada continuam legíveis, os mais recentes primeiro, até serem depurados; `organization_not_found` só é devolvido para um id sem organização, sem cursor e sem eventos.

## Funções com âmbito de organização {#organization-scoped-roles}

`OrganizationMembership.Roles` contém as funções que um utilizador tem **dentro** dessa organização. Os nomes provêm do catálogo de funções já existente do inquilino: um ISV declara "Auditor" uma vez, e cada cliente concede-a às suas próprias pessoas.

```csharp
membership.Roles = ["Auditor", "Site Manager"];
```

`OrganizationMembership.GroupRoles` contém as que os [grupos SCIM](scim#groups) da organização dão. É mantido à parte, para que guardar `Roles` nunca torne permanente a função de um grupo. `EffectiveRoles()` é a junção das duas, e é o que conta sempre que esta secção fala de funções.

São unidas na claim `roles` juntamente com as funções atribuídas diretamente ao utilizador e as concedidas pela associação a grupos SCIM, sob a mesma verificação do âmbito `roles`. Um servidor de recursos não precisa de saber se uma função foi concedida ao nível de todo o inquilino ou por organização, mas **tem** de ler `org_id` juntamente com `roles`, porque o mesmo nome de função passa a significar "nesta organização".

Quatro regras delimitam isto:

- **Só uma organização selecionada explicitamente contribui com funções**: uma indicada pelo parâmetro `organization` ou por uma restrição de cliente com uma única entrada. Uma organização herdada de `AuthUser.OrganizationId` não contribui com nenhuma, a mesma assimetria que a verificação de associação tem.
- **Só uma associação `active` contribui.** Um membro convidado mas que não aceitou, ou suspenso, não concede nada, tal como não autoriza nada.
- **As funções nunca atravessam organizações.** São lidas da linha de associação identificada pela organização selecionada, pelo que uma função detida numa não consegue chegar a um token emitido para outra.
- **Os prefixos reservados são removidos.** Uma função que comece por `tenant:` ou `platform:` é descartada na união e registada ao nível Warning. Uma linha de associação são dados com âmbito de cliente, pelo que uma associação capaz de conceder `tenant:admin` transformaria "pode gerir a minha própria organização" em "pode administrar o inquilino". As funções atribuídas diretamente e os mapeamentos de grupo SCIM→função ao nível de todo o inquilino, que nunca leem os grupos de uma organização, não são afetados: esses são escritos por um operador através de uma superfície de administração autenticada, que é a autoridade que uma linha de associação não tem.

As funções são relidas da linha de associação em cada rotação de atualização, pelo que alterá-las chega a uma sessão ativa na sua atualização seguinte.

As funções de todo o inquilino são **unidas com** as da organização, e não substituídas por elas: `tenant:admin` é autoridade do portal e mantém-se quando se seleciona uma organização.

### Member, Administrator e AccountOwner {#member-administrator-and-accountowner}

Uma aplicação cujas organizações têm membros comuns, administradores e um proprietário guarda essas funções aqui, sem um modelo de funções próprio: os nomes de função `Member`, `Administrator` e `AccountOwner` são escritos em `OrganizationMembership.Roles` como qualquer outra função com âmbito de organização, e chegam ao claim `roles` de um membro que inicia sessão para essa organização segundo as quatro regras acima.

```csharp
membership.Roles = ["AccountOwner"];
```

A biblioteca não dá aos três nomes qualquer significado próprio: não os verifica, não os ordena e não deixa que um implique outro, pelo que um membro que deva ter `Administrator` e `AccountOwner` tem ambos na lista. O que cada um permite é decisão do servidor de recursos. Uma alteração às funções de um membro através da [API de administração](admin-api#update-member) (ou de qualquer outro escritor) aciona `organization.member.roles_changed` quando os [eventos](#organization-events) estão ativados.

### Âmbitos condicionados por funções na autorização {#role-gated-scopes-at-authorize}

Um âmbito com `Scope.AllowedRoles` só é concedido a um utilizador que tenha uma dessas funções. Em `/connect/authorize`, a verificação é aplicada às funções que o token do código vai transportar em `roles`: as funções próprias da conta e, apenas quando há uma organização **selecionada explicitamente** (o parâmetro `organization`, uma ligação SSO com âmbito de organização, ou um cliente restrito a exatamente uma organização; ver [Precedência](#precedence)), as que um mapeamento de grupo SCIM concede, mais as da associação `active` a essa organização. Sem nenhuma organização selecionada, a verificação vê apenas as funções próprias da conta. Um âmbito condicionado a `Administrator` ou a `AccountOwner` é, por isso, concedido na autorização a um membro que tenha essa função na organização selecionada, como já acontece na atualização. Aplicam-se as mesmas quatro regras: uma organização herdada de `AuthUser.OrganizationId` não contribui com nenhuma, um membro convidado ou suspenso não contribui com nenhuma, uma organização desativada ou que o cliente não pode usar não contribui com nenhuma, e uma função com prefixo reservado é removida. A segunda regra tem uma exceção: uma associação em falta ou `invited` de um utilizador que a [associação automática](#verified-domains-and-automatic-membership) vai juntar na resolução do sujeito conta as funções que a linha juntada terá (nenhuma se a linha falta, as funções oferecidas se estava convidado), calculadas em memória e nunca escritas, de modo que a verificação e o token não podem divergir.

A consulta apenas lê. Só é feita quando as funções próprias da conta já custam um âmbito pedido, pelo que um anfitrião cujos âmbitos não nomeiam nenhuma função de organização não lê nada a mais e não vê diferença. Nunca escreve, recusa nem lança exceções: a associação automática e cada recusa ficam onde estavam, na resolução do titular. Um âmbito a que o utilizador continua a não ter direito é descartado, ou o pedido é recusado com `access_denied` se nenhum âmbito pedido sobreviver. O [fluxo de dispositivo](#device-flow) não tem parâmetro `organization` nem ligação SSO, mas um cliente de dispositivo restrito a exatamente uma organização seleciona-a (ver [Precedência](#precedence)); por isso, nas duas verificações do dispositivo (o ecrã de aprovação e a própria aprovação), às funções de quem aprova juntam-se, como na autorização, as que um mapeamento de grupo SCIM concede e as da sua associação `active` a essa organização. Um cliente de dispositivo sem restrição, ou com várias organizações, não seleciona nenhuma e as suas verificações veem apenas as funções próprias da conta.

## Selecionar uma organização num pedido de autorização {#selecting-an-organization-on-an-authorization-request}

Envie `organization` com o slug ou o id de uma organização:

```http
GET /connect/authorize
  ?client_id=mobiom-web
  &response_type=code
  &redirect_uri=https://audit.example.com/callback
  &scope=openid%20profile
  &organization=international-sos
  &code_challenge=...&code_challenge_method=S256
```

O valor tem de corresponder a `^[A-Za-z0-9._~-]{1,200}$` (o conjunto unreserved da RFC 3986); qualquer outra coisa é `invalid_request`. A forma como é resolvido depende das maiúsculas/minúsculas:

- **Qualquer carácter maiúsculo → resolvido apenas como id, exatamente.** Os slugs são apenas em minúsculas, pelo que um valor assim não pode ser um. Convertê-lo em minúsculas e consultar mesmo assim o índice de slugs equivaleria a perguntar "o slug de alguma organização é a forma em minúsculas deste id?", e, se fosse, a quem chama indicando um id seria entregue um cliente diferente.
- **Tudo em minúsculas → primeiro slug, depois id.** Pode ser qualquer um dos dois, e um slug é o que uma relying party normalmente envia. Não há ambiguidade porque um armazenamento recusa que um id e um slug partilhem um valor.

`org_slug` e `org_id` são aceites como alternativas: ambos são utilizados noutros fornecedores, e ignorar sem aviso aquele que este servidor não escolheu é pior do que aceitar ambos. Enviar dois que indiquem organizações *diferentes* é recusado com `invalid_request`: o pedido significa duas coisas e, fosse qual fosse a que o servidor escolhesse, à relying party teria sido indicada a outra. Repetir qualquer um dos três é recusado pela mesma razão que `redirect_uri`.

O parâmetro sobrevive à ida e volta pela interface de início de sessão, porque todo o URL de autorização viaja como `returnUrl`. Também funciona através de [Pushed Authorization Requests](par) sem trabalho adicional: o endpoint PAR guarda todos os campos que recebe, e `/connect/authorize` lê o payload enviado em vez da query.

### Precedência {#precedence}

A organização é resolvida por esta ordem:

1. **Numa atualização, a organização para a qual a concessão foi emitida.**
2. **A organização para a qual uma [ligação SSO com âmbito de organização](self-service-sso#organisation-scoped-connections) autenticou esta sessão.** A única origem aqui que foi *comprovada* em vez de afirmada por quem chama: o utilizador iniciou sessão num IdP que pertence a exatamente uma organização. Um pedido que indique uma organização diferente é recusado com `access_denied`, em vez de lhe ser emitida, sem aviso, a outra.
3. **O parâmetro `organization`.**
4. **`OAuthClient.RestrictedToOrganizationIds`, quando contém exatamente uma entrada.** Uma aplicação por cliente indica a sua organização uma vez, no registo, e a sua relying party nunca envia parâmetro nenhum. É este o formato que a maioria dos produtos com uma instância por cliente pretende.
5. **`AuthUser.OrganizationId`**: a organização guardada na própria conta.

As regras 1 a 4 são seleções *explícitas* e têm de satisfazer a associação. A regra 5 não exige uma associação: o próprio registo da conta é a afirmação de associação, e exigir uma segunda bloquearia todos os utilizadores pré-existentes no momento em que a organização correspondente fosse criada. Uma associação `suspended` ou `removed` prevalece sobre o registo; uma `invited` não, pelo que um `OrganizationId` da conta que nenhuma remoção tenha limpado continua a valer para quem também está convidado. Um membro `suspended` ou `removed` não herda nada de `AuthUser.OrganizationId` (o token não contém `org_id`), e remover uma associação, através da API de administração ou de `OrganizationOperations`, também limpa o `OrganizationId` da conta quando este indica essa organização, uma vez que uma linha eliminada não se distingue de uma que nunca existiu. Um anfitrião que elimine linhas de associação diretamente através de `IOrganizationMembershipStore` tem de limpar o campo ele próprio.

Remover um membro anota na conta o que a remoção retirou. O `OrganizationId` é reposto quando a associação da pessoa volta a estar `active` (adicionada pela API de membros ou pelo diretório da organização, ativada aí, por adesão através de um domínio verificado ou de um início de sessão pela ligação da própria organização, ou ao aceitar um convite), a menos que a conta tenha entretanto recebido outro. Voltar a adicioná-la como `invited` ou `suspended` deixa o campo vazio e mantém a anotação até lá. Uma suspensão só conta para a organização onde está: quando um valor legado designa duas organizações, uma associação ativa a uma delas permite que a conta continue a tê-lo, e remover a pessoa da outra mantém-no. Quando a adição e a remoção de uma mesma pessoa decorrem em simultâneo, o campo segue a associação que restar: sem nenhuma, a conta não mantém a organização. Um valor legado que designava duas organizações, e que a remoção de ambas retirou, é reposto ao voltar a adicionar a pessoa a qualquer uma delas.

As anotações são atributos personalizados da conta. A conta mantém-nas para as 20 organizações de que a pessoa foi removida mais recentemente. Para uma mais antiga, voltar a adicionar a pessoa não repõe nada e a criação pelo respetivo diretório é `409`. O mesmo acontece quando os atributos personalizados da conta não deixam espaço para uma anotação (mais de 32 500 caracteres em JSON tal como é guardado, contando os caracteres não ASCII como as sequências de escape de seis caracteres com que são escritos; mais de 24 000 no Azure Table com uma cifra de campos): a remoção prossegue sem ela e é registado um aviso, continua a esvaziar `OrganizationId`, e voltar a adicionar a pessoa não o repõe. Quando o valor que a remoção retirou já não designa a organização, como quando uma associada a um valor legado pelo nome a apresentar mudou de nome entretanto, a conta recebe antes o ID da organização.

Uma aplicação de [aprovisionamento](provisioning) que devolve uma organização está a atribuí-la. Uma conta sem `OrganizationId` fica com a que uma aplicação devolver, e uma aplicação que ainda não aprovisionou o utilizador continua a ser consultada mais tarde, por exemplo quando um cliente que a exige é autorizado pela primeira vez. Assim, uma aplicação que continue a devolver a organização para um membro removido volta a colocar a etiqueta: remova o membro também aí.

Antes de alguém se ter autenticado (descoberta do domínio de origem, a lista de fornecedores da página de início de sessão, `/sso-check`), não existe utilizador nem concessão, pelo que as regras 3, 4 e depois `ITenantContext.OrganizationId` são resolvidas por si. Consulte [Ligações com âmbito de organização](self-service-sso#organisation-scoped-connections).

## Restringir um cliente a uma organização {#restricting-a-client-to-an-organization}

```csharp
client.RestrictedToOrganizationIds = ["org_7f3a"];
```

Cada entrada tem de corresponder à forma de id de organização `^[A-Za-z0-9._~-]{1,200}$`; a API de administração responde `400 invalid_request` a uma entrada vazia ou malformada, porque uma restrição que liste um id que nenhum parâmetro `organization` consegue enviar não corresponde a nada, e uma restrição que não corresponde a nada recusa todos os pedidos. Uma lista `null` é normalizada para vazia.

Vazia (o que todos os clientes existentes têm) significa sem restrições. Um pedido cuja organização não esteja na lista é recusado com `access_denied`. Uma lista com uma entrada também seleciona, conforme a regra 4 acima. Uma lista com várias restringe, mas não seleciona: o pedido continua a ter de indicar uma, ou é recusado com `account_selection_required`.

## Organizações na página de início de sessão {#organizations-on-the-login-page}

Antes de alguém iniciar sessão não existe utilizador, pelo que a página de início de sessão tem de descobrir, a partir do próprio pedido, para que organização é. O `PreAuthOrganizationResolver` faz isso para a página de início de sessão pela ordem abaixo; ganha a primeira regra que indicar uma organização.

1. **Uma associação de anfitrião com autoridade.** O anfitrião associou o domínio do pedido a uma organização e marcou essa associação como tendo autoridade (ver [Associar um anfitrião a uma organização](#pinning-a-host-to-an-organization)). Uma associação que não indica nenhuma organização existente (uma que foi eliminada) não conta como associação: a resolução prossegue. A página de início de sessão fá-lo em silêncio; só a imposição em `/connect/authorize` e `/connect/par` regista um aviso.
2. **`organization` apenas em `/accept-invite`.**
3. **A organização do pedido de autorização**: `organization`, `org_slug` ou `org_id` na query de `returnUrl`, ou dentro do pedido enviado por push que o seu `request_uri` indica; nesse caso, os parâmetros e o cliente desse pedido substituem os do exterior.
4. **A única entrada de `RestrictedToOrganizationIds` de um cliente ativado.**
5. **Uma associação sem autoridade**, em último lugar.

Cada nome é resolvido primeiro como slug e depois como id, como em [Selecionar uma organização num pedido de autorização](#selecting-an-organization-on-an-authorization-request). Esta resolução não verifica se a organização está ativada, pelo que a página de início de sessão de uma organização desativada continua a mostrar a sua personalização visual; o endpoint de autorização continua a recusá-la. Qualquer falha resolve-se como nenhuma organização, nunca como uma página de erro.

### Associar um anfitrião a uma organização {#pinning-a-host-to-an-organization}

Um anfitrião marca como tendo autoridade a organização que resolveu para um pedido devolvendo `true` em `ITenantContext.OrganizationIdIsAuthoritative`, um membro de interface com implementação predefinida que vale `false`. Uma associação só tem autoridade quando isso é `true` e `OrganizationId` não está vazio. Um anfitrião que não define nenhum dos dois comporta-se como sempre: a associação fica em último lugar, como a regra 5 acima.

O servidor autónomo não precisa de código. Mapeie cada nome de anfitrião para o **id** de uma organização (não para um slug) em `Organizations:PinnedHosts`:

```json
{
  "Organizations": {
    "PinnedHosts": {
      "login.acme.example": "org_7f3a"
    }
  }
}
```

ou, sem ficheiro:

```bash
# environment
Organizations__PinnedHosts__login.acme.example=org_7f3a

# command line
--Organizations:PinnedHosts:login.acme.example=org_7f3a
```

O anfitrião é comparado, sem distinguir maiúsculas de minúsculas, com o nome de anfitrião do pedido, e a porta é ignorada. Uma entrada correspondente define `OrganizationId` e atribui-lhe autoridade; sem entrada, ou sem secção, nada muda. Um id que não indica nenhuma organização é uma associação pendente e é tratado como acima.

### O que uma associação com autoridade impõe {#what-an-authoritative-pin-enforces}

Sob uma associação com autoridade, `/connect/authorize` e `POST /connect/par` (e nenhum outro endpoint) ficam limitados à organização associada:

- A um pedido que não indica nenhuma organização (`organization`, `org_slug` ou `org_id`) é acrescentado `organization=<id associado>`: à query ou, no PAR, ao corpo do formulário. Num pedido de autorização que traga `request_uri`, a associação é aplicada aos parâmetros do pedido guardado que ele indica: se este não indicar nenhuma organização, é retomado com a associada e, se indicar outra, é recusado como se descreve abaixo. Estes nomes de parâmetro são comparados sem distinguir maiúsculas de minúsculas.
- Um pedido que indica a organização associada, por slug ou id, passa.
- Um pedido que indica qualquer outra organização, ou uma que não existe, é recusado e nunca redirecionado:

```http
HTTP/1.1 400 Bad Request
Cache-Control: no-store

{"error":"access_denied","error_description":"The requested organization is not available on this domain."}
```

- O PAR só é lido quando o corpo é `application/x-www-form-urlencoded`; qualquer outro corpo é recusado. Um comprimento declarado superior a 32 KiB fica a cargo do endpoint, que responde 413; um corpo sem comprimento declarado é lido até 32 KiB e recusado para além disso. O corpo é restaurado depois de lido.

As recusas que os endpoints já faziam depois de a organização ser escolhida (sem pertença, uma restrição de cliente, uma organização desativada) não mudam.

### Personalização visual da organização {#organization-branding}

`Organization.BrandingJson` é fundido campo a campo sobre a personalização visual que está por baixo por `OrganizationBranding.Merge(JsonObject tenantBranding, Organization organization, ILogger logger)`. Numa página de início de sessão é a do inquilino, com o [conjunto de personalização](branding#branding-sets) do cliente por cima quando a página tem um. Devolve um novo `JsonObject` e não altera a sua entrada. As regras:

- Uma chave nula ou ausente herda o valor por baixo.
- As chaves desconhecidas são ignoradas. As chaves são comparadas sem distinguir maiúsculas de minúsculas.
- Um valor do tipo JSON errado para a sua chave mantém o valor por baixo apenas para essa chave.
- `languages` substitui a lista por baixo; não é fundida.
- Um `BrandingJson` malformado, ou que não seja um objeto JSON, não altera nada.
- Uma organização não pode definir `showRegistration`; mantém sempre o valor por baixo.

As chaves que uma organização pode definir são as opções de personalização visual da aplicação de início de sessão (ver [Personalização visual](branding)) e as cinco cores do e-mail (`emailBg`, `emailHeaderColor`, `emailCardBg`, `emailFooterColor`, `emailLogoBg`).

### O payload de arranque do início de sessão {#the-login-boot-payload}

O `LoginBootPayloadBuilder` faz uma resolução para a página de início de sessão e devolve `{ branding, providers, organization }`: a personalização visual fundida (a do inquilino, depois o [conjunto de personalização](branding#branding-sets) do cliente e depois a da organização), a lista de fornecedores dessa organização e `organization` como `{ id, slug, name }` ou `null`. O `MapAuthagonalLoginFallback()` serve o `index.html` da aplicação de início de sessão com esse payload incorporado como `<script type="application/json" id="authagonal-boot">` mesmo antes de `</head>`; o servidor autónomo chama-o. Ver [Personalização visual](branding#organisation-name).

## As claims {#the-claims}

Tanto no ID token como no token de acesso:

| Claim | Valor | Âmbito |
|---|---|---|
| `org_id` | `Organization.Id` | nenhum; sempre presente quando o titular tem uma organização |
| `org_slug` | `Organization.Slug` | nenhum; sempre presente quando a organização é um registo real |
| `org_name` | `Organization.DisplayName` | `profile` |

**`org_id` e `org_slug` deliberadamente não estão condicionados a um âmbito.** São contexto de autorização, não dados de perfil: indicam por que cliente o token pode agir, que é a primeira coisa que um servidor de recursos com vários clientes verifica, antes de decidir se lhe interessa um nome, e muitas vezes num token que não pediu perfil nenhum. Com uma condição `profile`, um cliente só de API que pedisse apenas `openid` recebia um token sem organização, o que se lê como "não pertence a ninguém": o servidor de recursos ou recusa quem chama legitimamente, ou trata o token como sem âmbito e serve a partir dele os dados de todos os clientes. A segunda falha é silenciosa, e é a que importa.

Libertá-las sem condição não revela nada que o cliente não tivesse já estabelecido: escolheu a organização, ou está restrito a uma. `org_name` mantém a condição `profile` porque é apresentação, e nada deve basear autorizações nela.

Uma conta sem organização não emite nenhuma das três, pelo que um token que antes não tinha claims de organização continua a não ter nenhuma.

As três são reservadas: nenhuma lista `UserClaims` de um âmbito e nenhum atributo de utilizador personalizado as consegue produzir ou substituir. Isso é especialmente importante para `org_slug`, que é a chave estável que uma relying party compara com a instância do cliente que está a servir. Uma que fosse autodeclarada seria a resposta a essa comparação.

Uma conta com um id de organização que não corresponda a nenhum registo emite apenas `org_id`. A ausência de `org_slug` significa "não existe slug", nunca "retido".

**Valide `org_id` na sua aplicação:**

```csharp
var orgId = User.FindFirst("org_id")?.Value;
if (!string.Equals(orgId, ThisInstanceOrganizationId, StringComparison.Ordinal))
    return Results.Forbid();
```

## Userinfo, introspeção e troca de tokens {#userinfo-introspection-and-token-exchange}

**`/connect/userinfo`** responde com `org_id`, `org_slug`, `org_name` e `roles` a partir do **token apresentado**, não do registo do utilizador. `org_id` e `org_slug` são devolvidos sempre que o token os contém e a organização ainda vale para a pessoa (ver [Atualização](#refresh)), sem condição de âmbito, pela mesma razão pela qual não estão condicionados no próprio token; `org_name` precisa de `profile`. É a única origem que pode estar correta a partir do momento em que um utilizador pode pertencer a várias organizações: a conta tem uma predefinição, enquanto o token indica a organização para a qual a concessão foi efetivamente emitida. Os campos de perfil (`email`, `name`, `phone_number`) continuam a ser lidos em tempo real: são os dados atuais do titular, que é para o que serve o userinfo.

Assim, voltar a etiquetar uma conta não altera o que o userinfo diz sobre um token já emitido, e a um utilizador com sessão iniciada na organização B nunca é indicado o `org_id` A pelo mesmo servidor que colocou B no seu ID token.

**`/connect/introspect`** inclui `org_id` e `org_slug` quando o token os contém e a organização ainda vale para a pessoa. Um servidor de recursos que valide ele próprio o JWT lê-os do token; um que, em vez disso, faça introspeção obtém agora a mesma resposta.

**A troca de tokens RFC 8693** transporta `org_id`, `org_slug` e `org_name` do token do titular para o token trocado, e aplica-lhes o `RestrictedToOrganizationIds` do cliente que **faz a troca**: um cliente registado para servir um cliente final não consegue trocar o token de outro cliente final, nem trocar um token que não contenha organização nenhuma. Como `org_id` não está condicionado, essa verificação também funciona para um token de servidor de recursos emitido sem o âmbito `profile`: com o condicionamento antigo, um token assim parecia não atribuído, e a um cliente restrito era recusado o seu próprio tráfego. Uma recusa é `invalid_target`, em linha com as outras recusas de política de destino nesse caminho. Uma troca é uma projeção de uma sessão existente, e uma projeção que descartasse a organização em nome da qual estava a agir ficaria sem atribuição em vez de mais restrita. O `ITokenExchangeSubjectTransformer` de um anfitrião pode ainda assim vincular deliberadamente a troca a outra organização (é para isso que servem as trocas vinculadas a um contexto), mas tem de o declarar.

Uma organização que o transformador vincula, ou seja, uma que ele coloca no sujeito e que difere da que o sujeito tinha quando lhe foi entregue, é uma decisão do anfitrião e não depende de a organização valer para a pessoa, e o token trocado regista-o na claim `org_bound_by_host`. `/connect/userinfo` e `/connect/introspect` indicam a organização de um token assim tal como o token a diz, sem a verificação de associação descrita acima: também quando a organização exige uma associação que a pessoa não tem, e quando o id não tem registo de organização. **Cabe ao anfitrião pôr fim a uma organização vinculada**: nada do que se faça a uma associação ou à organização a retira das respostas sobre um token já emitido, que a nomeia até expirar ou ser revogado. Nenhum atributo personalizado, claim de âmbito, atributo do transformador nem cliente consegue pôr essa claim num token ou retirá-la, e nenhum dos dois endpoints a devolve. Não é definida quando o transformador deixa a organização como estava. É o transformador que define o slug e o nome da organização que vincula: um `org_slug` ou um `org_name` que deixe tal como lhe foi entregue não consta do token trocado. Isso é avaliado pelo valor, pelo que, quando a organização vinculada tem exatamente o mesmo nome que a entregue, o token não leva `org_name`. Os papéis e os grupos ficam como foram entregues, incluindo os que se tinham na organização de que se desvinculou, pelo que um transformador que vincula outra organização os define ele próprio. Uma nova troca de um token assim não transporta a claim: a associação é lida de novo, como para qualquer token do sujeito, pelo que uma organização que não vale para a pessoa é aí abandonada, a menos que o transformador a vincule novamente.

Uma troca dá, quanto à organização, apenas o que uma renovação (refresh) do token do titular daria nesse momento, pelo que a pertença é lida de novo. Quando a pessoa foi entretanto suspensa ou removida da organização, a organização foi desativada ou eliminada, ou esta exige pertença para os tokens e a pessoa já não a tem, o novo token não leva `org_id`, `org_slug` nem `org_name`, e um cliente restrito a organizações é recusado com `invalid_target`. Os papéis e grupos que a conta já não tem ficam de fora, assim como um scope aberto apenas a um papel que ela já não tem; um pedido que nomeie um scope assim é recusado com `invalid_scope`. A verificação é `IOidcSubjectResolver.ResolveExchangeStandingAsync`: o resolver do repositório de utilizadores da biblioteca implementa-a, e um host com um resolver próprio implementa-a também, ou as suas trocas copiam estes claims do token do titular sem os verificar.

## Atualização {#refresh}

A organização para a qual uma concessão foi emitida é transportada através de cada rotação de atualização, e verificada de novo em cada uma. Por isso, três coisas produzem efeito na rotação seguinte, em vez de esperarem que termine o tempo de vida da atualização:

- remover ou suspender uma associação,
- desativar uma organização (`Enabled = false`),
- restringir o `RestrictedToOrganizationIds` de um cliente.

**Cada uma recusa a atualização; nenhuma revoga a concessão.** O token de atualização apresentado fica por consumir e a família fica intacta, pelo que a cadeia continua a poder ser recusada enquanto a condição se mantiver e retoma no momento em que deixar de se verificar: repor uma associação, ou voltar a ativar uma organização, recupera a sessão sem novo início de sessão. A concessão continua a expirar ao fim do seu próprio tempo de vida absoluto. É o mesmo formato de um utilizador desativado, cujas atualizações são recusadas enquanto `IsActive` for false.

A primeira das três tem uma exceção. Uma organização com [`RequireMembershipForTokens`](#turning-the-membership-gate-off) desativado não recusa nada por causa de uma associação: quando foi selecionada explicitamente, os novos tokens e as atualizações continuam a indicá-la para uma pessoa que entretanto foi suspensa ou removida, sem as funções da associação. `/connect/userinfo` e `/connect/introspect` omitem-na enquanto houver uma linha `suspended` ou `removed` registada; após uma remoção que eliminou a linha, continuam a indicá-la.

Para terminar efetivamente uma sessão, revogue a concessão: `POST /connect/revocation` com o token de atualização, ou `GrantRevocation` do lado do anfitrião. Desativar uma organização é uma barreira, não uma revogação.

Uma concessão que apenas herdou a organização da conta é, em vez disso, derivada de novo em cada rotação, pelo que voltar a etiquetar uma conta continua a produzir efeito. O mesmo acontece com uma suspensão ou remoção: a atualização é bem-sucedida e os novos tokens não contêm `org_id`. Um cliente restrito a duas ou mais organizações é a exceção: sem nenhuma organização que se possa inferir, não há com que escolher entre elas, e a atualização é recusada com `400 invalid_grant` enquanto essa situação durar.

Uma suspensão ou remoção não altera os tokens de acesso já emitidos: um servidor de recursos que verifica um token por si próprio lê `org_id` nele até ele expirar. `/connect/userinfo` e `/connect/introspect` leem de novo a associação, como faz a troca de tokens, e omitem `org_id`, `org_slug` e `org_name` assim que a organização deixa de valer para a pessoa, a menos que o anfitrião a tenha [vinculado numa troca de tokens](#userinfo-introspection-and-token-exchange). O token continua válido para a pessoa. No caso de uma conta eliminada, o userinfo recusa o token, e a introspeção continua a indicá-lo como ativo mas omite `org_id` e `org_slug` nas mesmas condições. Se o seu anfitrião tiver um `IOidcSubjectResolver` próprio, implemente nele `ResolveExchangeStandingAsync`. Sem esse método, o userinfo e a introspeção indicam a organização nomeada no token, mesmo depois de a pessoa ter sido suspensa nela ou removida dela.

**Mudar de organização é um novo pedido de autorização**, não uma atualização. Envie novamente `/connect/authorize` com outro `organization`; a sessão existente é reutilizada, pelo que não há segundo início de sessão, e começa uma nova concessão. Não espere que o endpoint de atualização mude de organização: não tem user agent nem consentimento, e a concessão regista os âmbitos aprovados para a organização para a qual foi emitida.

## Desativar a verificação de associação {#turning-the-membership-gate-off}

```csharp
organization.RequireMembershipForTokens = false;
```

Ativa por predefinição. Desative-a numa implementação que utilize organizações para personalização visual e encaminhamento, e não para controlo de acesso: qualquer pessoa que consiga indicar a organização recebe então um token para ela. Uma organização cuja associação é meramente indicativa não é uma fronteira; faça essa escolha deliberadamente.

## Recusar uma emissão a partir de um hook do anfitrião {#refusing-an-issuance-from-a-host-hook}

`IAuthHook.OnTokenIssuingAsync` é acionado imediatamente antes de as concessões `authorization_code`, `refresh_token` e `device_code` emitirem o que quer que seja, com o titular resolvido:

```csharp
public Task OnTokenIssuingAsync(TokenIssuanceContext context, CancellationToken ct = default)
{
    if (IsOffboarded(context.SubjectId, context.ClientId))
        throw new InvalidOperationException("This account is being offboarded.");
    return Task.CompletedTask;
}
```

Lançar uma exceção recusa a emissão com `access_denied` e a mensagem da exceção como `error_description`; lançar antes uma `ProtocolTokenException` indica o seu próprio erro OAuth. No caminho de atualização, a verificação é executada **antes** da rotação, pelo que uma recusa deixa o token de atualização apresentado por consumir e a família intacta: "agora não" não é "termine esta sessão".

É um membro de interface predefinido, pelo que um `IAuthHook` existente que não o substitua não é afetado. As duas emissões agênticas (`client_credentials` e troca de tokens, cada uma com um perfil de agente) acionam-no exatamente como antes.

## Recusas {#refusals}

| Condição | Erro |
|---|---|
| Dois seletores que indicam organizações diferentes | `invalid_request` |
| Qualquer seletor repetido | `invalid_request` (entregue diretamente, não refletido para `redirect_uri`) |
| A organização indicada não existe | `access_denied` |
| A organização está desativada | `access_denied` |
| O cliente não tem permissão para esta organização | `access_denied` |
| O utilizador não é um membro ativo (seleção explícita) | `access_denied` |
| O cliente serve várias organizações e o pedido não indicou nenhuma | `account_selection_required` |

## Fluxo de dispositivo {#device-flow}

A concessão de dispositivo não tem um pedido de autorização que transporte um parâmetro, pelo que recorre à restrição do cliente e depois à predefinição da conta. Um cliente de dispositivo que tenha de estar fixado a uma organização deve ser registado com um `RestrictedToOrganizationIds` de uma única entrada.

## Atualizar uma implementação existente {#upgrading-an-existing-deployment}

Nada muda até existir uma organização. Sem registos:

- nenhum pedido consegue selecionar uma organização,
- nenhuma verificação de associação entra em ação,
- uma conta com um `OrganizationId` antigo continua a emitir `org_id` a partir do registo do utilizador, exatamente como antes,
- um token de um utilizador sem organização não contém nenhuma das três claims,
- os âmbitos condicionados por funções são filtrados na autorização apenas com as funções próprias da conta, como antes,
- nenhum evento de organização é registado nem entregue, e não existe nenhuma tabela para eles, até um anfitrião chamar `AddAuthagonalOrganizationEvents`.

Uma associação removida por uma versão anterior deixava o `OrganizationId` da conta no lugar, e essa conta não se distingue de uma que nunca teve uma associação. Para que deixe de transportar essa organização, volte a adicionar a associação como `suspended`.

Depois de criar organizações, conceda as associações **antes** de apontar um cliente ou uma relying party para uma delas: uma seleção explícita exige uma associação ativa, e um cliente cujos utilizadores tenham registos mas não tenham associações será recusado.

As regras de login e os domínios de registro ficam desligados até serem configurados. Sem eles, todo login, registro e redefinição de senha responde como antes, a declaração `sign_in_method` da sessão não muda nenhum token, e uma organização ou conexão armazenada antes é lida sem regra e sem domínios de registro.
