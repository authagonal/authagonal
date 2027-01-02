---
layout: default
title: Migração
locale: pt
---

# Migração a partir do Duende IdentityServer

O pacote `Authagonal.Migration` executa uma migração única do Duende IdentityServer + SQL
Server para os armazenamentos do Authagonal. O mesmo motor está disponível de duas formas:

- **Executor alojado** (recomendado): um serviço em segundo plano dentro do seu anfitrião Authagonal que executa a
  migração uma vez na implementação, condicionado à liderança do cluster, sem bloquear o arranque.
- **CLI**: `tools/Authagonal.Migration.Cli`, para execuções locais/offline contra um destino Table Storage.

O SqlClient existe apenas neste pacote, pelo que os anfitriões que não migram nunca o herdam.

## Antes de atualizar: termine uma migração inacabada {#before-you-upgrade-finish-an-unfinished-migration}

**Se uma execução de migração de uma versão ou compilação anterior parou, ou falhou antes de a sua passagem de MFA terminar, termine a migração com a [CLI](#cli) desta versão antes de o servidor atualizado aceitar inícios de sessão.**

- **Porquê.** Os utilizadores que essa execução escreveu podem ter a MFA ativa e ainda nenhum fator. Até uma passagem de MFA ter êxito, o servidor atualizado oferece a esse utilizador uma nova configuração depois da palavra-passe. Quando a conclui, o autenticador da origem nunca é importado.
- **O executor alojado não o consegue fazer.** Corre em segundo plano num servidor que já está à escuta (por predefinição arranca 30 segundos depois). Mantenha-o desligado enquanto a CLI corre.
- **É afetado?** É, se o relatório da sua última execução real tiver um erro `Mfa:`, ou se essa execução nunca terminou. Para verificar, execute a CLI desta versão com `--DryRun true`: `MfaCredentialsCreated` acima de `0` significa que ainda há fatores por copiar (os de utilizadores que ainda não estão no destino também contam). Indica ainda, num aviso, quem já tem um fator próprio em vez do da origem.

Execute a CLI até terminar com `0`. Se a CLI não conseguir escrever no seu destino, porque cifra dados pessoais ou não é Azure Table Storage, mantenha os inícios de sessão afastados do servidor atualizado até o executor alojado terminar sem erros. Dê ao executor uma nova `Migration:Version`: uma versão anterior à v0.22.0 podia marcar uma execução como concluída apesar de uma passagem ter falhado, e o executor ignora uma versão concluída. Seja qual for o seu destino, ele guarda esse marcador no Azure Table Storage, pelo que precisa de `Storage:ConnectionString` ou `Storage:TableServiceUri`. Num anfitrião SQL ou DynamoDB que regista o seu fornecedor antes de `AddAuthagonal`, como mostra a [Instalação](installation), qualquer uma das duas definições na configuração do servidor também muda o seu anel de chaves de Data Protection para o Azure Blob Storage, pelo que as pessoas que já iniciaram sessão são desligadas; se o seu servidor não funciona hoje com uma delas, forneça-a apenas a `AddAuthagonalDuendeMigration`, numa `IConfiguration` própria que também contenha a secção `Migration`, e o anel de chaves fica onde está.

## Executor alojado {#hosted-runner}

Adicione-o depois de `AddAuthagonal` (depende dos armazenamentos, do fornecedor de segredos e da liderança do cluster):

```csharp
builder.Services.AddAuthagonal(builder.Configuration, c => c.UseAzureStorage(blob, table));
builder.Services.AddAuthagonalDuendeMigration(builder.Configuration);

var app = builder.Build();
app.MapAuthagonalEndpoints();
app.MapAuthagonalDuendeMigration();   // GET /admin/migration/status
```

A segunda chamada `Map` é obrigatória e separada: este pacote referencia `Authagonal.Server`, pelo que
`MapAuthagonalEndpoints` não o consegue alcançar. Sem ela, `GET /admin/migration/status` responde 404,
o que não se distingue de uma recusa pela política `IdentityAdmin`, e a execução regista um aviso no arranque
a indicá-lo.

Configure através da secção `Migration`:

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

O executor:

1. Aguarda `StartupDelaySeconds` (os serviços de inicialização de dados terminam primeiro; o arranque nunca é bloqueado).
2. Não faz nada se já existir um marcador `Completed` que não seja `DryRun` para `Version`.
3. Aguarda até `LeaseWaitMinutes` para se tornar líder do cluster (apenas um pod executa a migração).
4. Escreve um marcador `Started`, executa o motor e depois um marcador `Completed`/`Failed` com o relatório.

Perder a liderança a meio da execução cancela o motor; o novo líder volta a executá-lo, o que é seguro porque todas as
passagens são idempotentes. Consulte o progresso em `GET /admin/migration/status` (protegido pela política
`IdentityAdmin`).

## CLI {#cli}

```bash
docker run authagonal-migration \
  --Source:ConnectionString "Server=sql.example.com;Database=Identity;User Id=...;Password=...;" \
  --Target:ConnectionString "DefaultEndpointsProtocol=https;AccountName=...;AccountKey=...;TableEndpoint=https://..." \
  --DryRun true --UsersMode CreateOnly
```

(Sem separador `--` depois do nome da imagem.) Ou a partir do código-fonte:

```bash
dotnet run --project tools/Authagonal.Migration.Cli -- \
  --Source:ConnectionString "Server=...;Database=...;" \
  --Target:ConnectionString "DefaultEndpointsProtocol=https;..." \
  --DryRun true
```

A linha de comandos é verificada antes de se ligar a seja o que for ou de se escrever algo. Um argumento que a ferramenta não conheça, uma opção sem o seu valor ou um valor que não consiga ler (um interruptor a que se dê algo diferente de `true` ou `false`, um modo que não tem) é comunicado e a ferramenta sai com `1`. Um interruptor sozinho significa `true`, `--dry-run` é o mesmo que `--DryRun`, e os nomes e os valores ignoram maiúsculas e minúsculas. `--help` lista as opções. Um dry run não escreve nada no destino nem cria tabelas nele.

## O que é migrado {#what-gets-migrated}

| Origem (SQL Server) | Destino | Notas |
|---|---|---|
| `AspNetUsers` + `AspNetUserClaims` | Utilizadores + índices de email/nome | Os IDs são preservados textualmente. Conversão de claims: `given_name`→FirstName, `family_name`→LastName, `company`→CompanyName, `org_id`→OrganizationId (também as variantes xmlsoap); as claims de email são descartadas; tudo o resto → atributos personalizados. Os tipos de claim são comparados sem distinguir maiúsculas de minúsculas, pelo que `Company`, `company` e `COMPANY` são uma única claim e qualquer outro tipo de claim, `Industry` por exemplo, chega, com qualquer capitalização, como um único atributo personalizado; as claims são lidas por ordem de `Id` da claim e a última linha de cada tipo prevalece. Hashes de palavra-passe nulos (utilizadores apenas com SSO externo) não são problema. Quando o `AspNetUsers` de origem as tem, as colunas `FirstName`, `LastName`, `DateCreated`, `IsBlocked`, `IsDeleted`, `ChangePassword` e `PhoneNumberConfirmed` também são transportadas (esquemas ao estilo IdentityExpress; um esquema Duende simples sem elas migra como antes): uma coluna `FirstName`/`LastName` não vazia prevalece sobre as claims `given_name`/`family_name`, um utilizador bloqueado ou eliminado é migrado como inativo (`IsActive = false`, pelo que não consegue iniciar sessão), `DateCreated` passa a ser a data de criação do utilizador (caso contrário, a hora da migração), `ChangePassword` obriga o utilizador a alterar a palavra-passe no primeiro início de sessão com palavra-passe, e `PhoneNumberConfirmed` é mantida junto do número de telefone (ver abaixo). Os hashes BCrypt, ASP.NET Identity V2 e ASP.NET Identity V3 (todos os PRF da Microsoft: HMAC-SHA1, SHA256, SHA512) são verificados sem alterações e atualizados para PBKDF2 nativo no início de sessão seguinte. |
| `AspNetUserLogins` | UserLogins | Um início de sessão que o destino tenha noutro utilizador permanece lá, com um aviso; de várias linhas da origem para o mesmo fornecedor e chave, prevalece uma que não esteja eliminada, depois uma que não esteja bloqueada, depois o id de utilizador mais baixo |
| `AspNetRoles` + `AspNetUserRoles` | Funções + ligações de funções dos utilizadores | Um mapa de ID de função→nome resolve as atribuições dos utilizadores |
| `ApiScopes` + `IdentityResources` | Âmbitos | Os nomes já existentes (de inicialização) são ignorados; as claims dos âmbitos são copiadas |
| `Clients` do Duende + tabelas filhas | Clientes | Segredos marcados com `SHA256$`/`SHA512$` consoante o comprimento do digest (os restantes são descartados com um aviso); os segredos expirados são ignorados; os clientes definidos na configuração prevalecem (são ignorados) |
| `ApiResources` do Duende | (achatados) | Audiências → clientes criados pela migração; claims de recursos → âmbitos criados pela migração |
| `SamlProviderConfigurations` | SamlProviders + SsoDomains | O CSV `AllowedDomains` é dividido em registos de domínio SSO |
| `OidcProviderConfigurations` | OidcProviders + SsoDomains | A mesma divisão de domínios |
| `AspNetUserTokens` (`AuthenticatorKey`, `RecoveryCodes`) | MfaCredentials | Segredo TOTP base32→protegido (`duende-totp`); códigos de recuperação com hash (`duende-rc-{n}`); apenas para um utilizador com `TwoFactorEnabled`; escritos antes da linha de um utilizador que a execução cria; um utilizador que já esteja no destino com qualquer credencial confirmada é ignorado |
| `PersistedGrants` do Duende (tokens de atualização) | Concessões | **Impossível com o Duende de origem**, ver abaixo. Exige `MigrateRefreshTokens` *e* `SourceGrantKeysAreUnhashed`; caso contrário, é ignorado com um aviso e os utilizadores voltam a iniciar sessão. |

### Alteração de palavra-passe, confirmação do telefone, claims e tipos de coluna {#password-change-phone-confirmation-claims-and-column-types}

Estas colunas e claims opcionais de `AspNetUsers` são lidas quando a origem as tem; uma origem sem elas migra como antes.

- **`ChangePassword` torna-se uma alteração de palavra-passe obrigatória.** Um utilizador cuja coluna `ChangePassword` esteja ativa (um `bit`, ou um tipo inteiro em que qualquer valor diferente de zero conta como ativo; uma coluna em falta ou um NULL contam como inativo) é migrado assinalado como `PasswordChangeRequired`. O indicador não impede que a palavra-passe funcione, impede a sessão: no primeiro início de sessão com palavra-passe do utilizador, depois de a palavra-passe e qualquer passo de MFA que o utilizador tenha ou tenha de registar serem superados, não é emitida nenhuma sessão e o início de sessão responde `403` com `password_change_required` e um `resetToken` de utilização única, o mesmo tipo de token que um email de palavra-passe esquecida transporta. A aplicação de início de sessão leva essa resposta à sua página de reposição (`/reset-password?p=<token>&reason=password_change_required`), que explica porque é que o utilizador ali está; ao definir aí a nova palavra-passe, o indicador é limpo e o início de sessão seguinte é um normal. Apenas os inícios de sessão com palavra-passe são controlados: os de SAML, OIDC e passkey não. Consulte a [API de autenticação](auth-api#login).
- **`PhoneNumberConfirmed` é transportada** (lida como `ChangePassword`) e a API de administração devolve-a junto de `phone`: `phoneNumberConfirmed` nas respostas de obtenção, listagem, pesquisa, por email e atualização (consulte a [API de administração](admin-api#users)). Os tokens e o userinfo não mudam: `phone_number_verified` não é emitida.
- **Todos os tipos de claim, qualquer que seja a capitalização, `Company` e `Industry` entre eles.** `Company`, `company` e `COMPANY` definem todas o nome da empresa do utilizador, e qualquer outro tipo de claim é um único atributo personalizado, qualquer que seja a capitalização: `Industry`, `industry` e `INDUSTRY` chegam como um só (com a grafia da linha de claim lida em último lugar).
- **As colunas de indicador ilegíveis fazem falhar a passagem dos utilizadores.** Uma coluna `ChangePassword`, `PhoneNumberConfirmed`, `IsBlocked` ou `IsDeleted` que não seja `bit` nem um tipo inteiro faz falhar a passagem dos utilizadores e não escreve nenhum utilizador, em vez de os migrar como se o indicador estivesse inativo.
- **Tipos de coluna da origem.** Um `DateCreated` do tipo `datetimeoffset`, `datetime` ou `datetime2` é lido (`datetime` e `datetime2` não têm desfasamento e são lidos como UTC), e uma base de dados de origem criada com uma ordenação sensível a maiúsculas e minúsculas (por exemplo `Latin1_General_100_CS_AS`) migra sem perder nada. O conjunto de testes migra uma de cada.

### Um endereço de correio, um utilizador {#one-email-address-one-user}

O Authagonal guarda um utilizador por endereço de correio, comparado sem distinguir maiúsculas de minúsculas, e uma origem Duende pode ter vários. A passagem de utilizadores dá o endereço a um deles e ignora os restantes, com um aviso que indica os dois ids:

1. um utilizador que já está no destino mantém-no, a menos que um `Upsert` o mude para outro endereço;
2. em `CreateOnly` uma linha que já está no destino não é reescrita, pelo que não pode ganhar um endereço que lá não tem;
3. caso contrário, uma linha da origem não eliminada prevalece sobre uma eliminada, depois uma não bloqueada sobre uma bloqueada e, por fim, o id mais baixo em ordem ordinal.

Uma linha que o destino recusa é tentada de novo depois das outras, enquanto isso permitir escrever outra linha, pelo que em `Upsert` um endereço que um utilizador deixou chega ao utilizador que o tem agora, seja qual for escrito primeiro. Dois utilizadores que trocaram de endereço bloqueiam-se mutuamente; ambos são comunicados e ficam como estavam.

Para um utilizador ignorado sem linha no destino, nada que dependa do seu id é escrito (inícios de sessão externos, MFA, tokens de atualização), e cada passagem conta como ignorado o que deixou de fora. Um utilizador ignorado que já tem uma linha mantém-na como está: nada mais do que a origem diz sobre essa linha, incluindo a desativação, é aplicado, embora os seus inícios de sessão, fatores e tokens de atualização continuem a ser copiados. O aviso di-lo. Uma linha ignorada é um aviso, não um erro: a execução conclui-se e a CLI termina com `0`, por isso leia os avisos do relatório. Para dar o endereço a outra linha, corrija os endereços na origem (e elimine do destino quem o detém, se já lá estiver) e execute de novo.

### Utilizadores com dois fatores {#two-factor-users}

`TwoFactorEnabled` é transposto como `MfaEnabled`, possa ou não ser copiado um fator. Só migram uma chave de autenticador e os códigos de recuperação, e apenas para um utilizador com dois fatores ativos: o ASP.NET Identity cria a chave na primeira visita à sua página de configuração, pelo que com os dois fatores desativados pode nunca ter sido verificada, e nem ela nem os códigos de recuperação são copiados. No ASP.NET Identity, dois fatores sem uma chave de autenticador significa normalmente códigos por email ou SMS, que não têm nada a copiar. Desativar a MFA para esses utilizadores retiraria uma proteção que tinham, por isso mantém-se ativa: no início de sessão seguinte (por palavra-passe, ou através de uma ligação SAML ou OIDC que desafie para MFA) é-lhes pedido que configurem um fator antes de obterem uma sessão, seja qual for a `MfaPolicy` do cliente. Até lá, o primeiro fator, sozinho, decide quem se inscreve.

Um utilizador que a execução cria recebe a sua chave de autenticador e os seus códigos de recuperação antes da sua linha, pelo que a execução pode escrever num destino que já está a servir inícios de sessão. A mesma ordem aplica-se quando `Upsert` ativa a MFA para um utilizador que já lá está. Se um fator não puder ser armazenado, a linha não é escrita, a passagem de utilizadores falha, e executar de novo completa-a. Até a passagem de MFA no final chegar a eles, um utilizador que ative os dois fatores na origem enquanto a execução está a ler utilizadores ainda pode ter a MFA ativa e nenhum fator, tal como um [que uma execução anterior deixou assim](#before-you-upgrade-finish-an-unfinished-migration).

Uma nova execução com `Upsert` não desativa a MFA de um utilizador que a tem ativa e com um fator confirmado no destino, diga a origem o que disser. Por isso, desativar os dois fatores na origem depois de esse utilizador ter sido migrado não o alcança; reponha-o no destino se for isso que pretende.

**Limitação conhecida: contas migradas por uma versão ou compilação anterior.** A sua execução copiava a chave e os códigos de recuperação de utilizadores com dois fatores desativados, e a sua repetição com `Upsert` podia desativar a MFA por cima de um fator registado no destino. Executar esta versão não altera nenhuma das duas coisas. Os candidatos são os utilizadores da origem com `TwoFactorEnabled` a false; `GET /api/v1/profile/{userId}/mfa` mostra o que precisa de atenção:

- `enabled` é `false` enquanto `methods` lista um fator cujo nome não termina em `(pending)`: a MFA está desativada com um fator registado, e uma palavra-passe sozinha pode acrescentar um método de início de sessão.
- `methods` lista o id `duende-totp` ou `duende-rc-{n}`: a chave da origem ou um código de recuperação está na conta e é aceite como segundo fator assim que a MFA estiver ativa.

`DELETE /api/v1/profile/{userId}/mfa` remove todos os fatores, desativa a MFA e termina as sessões do utilizador; numa política `Required`, volta a registar-se no início de sessão seguinte. `DELETE /api/v1/profile/{userId}/mfa/{credentialId}` remove um.

A execução avisa com o número de utilizadores que transpõe com a MFA ativa e nenhum fator (uma configuração de fator que nunca foi concluída não conta como um) e com os ids dos primeiros 20 (por ordem de id), para que os possa avisar antecipadamente ou repô-los.

## Opções {#options}

| Opção | Predefinição | Descrição |
|---|---|---|
| `Enabled` | `false` | Interruptor geral do executor alojado |
| `DryRun` | `false` | Percorre a origem e produz o relatório de validação completo (conjunto de caracteres/comprimento dos IDs, emails duplicados, inventário de tabelas/colunas, contagens por passagem) sem escrever nada. As suas contagens de utilizadores e de inícios de sessão e os avisos de colisão são os de uma execução real contra o destino tal como está, com uma exceção: um dry run não repara nenhum índice, pelo que, quando um utilizador no destino que não está indexado por email partilha um endereço, pode indicar o outro como vencedor |
| `Version` | `"1"` | Marcador de execução. Incremente-o para voltar a executar uma passagem delta. Só um marcador `Completed` que não seja `DryRun` impede uma nova execução |
| `UsersMode` | `CreateOnly` | `CreateOnly` ignora os utilizadores existentes; `Upsert` substitui-os. **Nunca use `Upsert` depois da transição**: escreve a origem por cima do que mudou aqui desde então (palavras-passe, bloqueios, desativações, o carimbo de segurança, campos do perfil). A MFA mantém-se ativa para um utilizador com um fator confirmado aqui. [O que é substituído](#what-an-upsert-rerun-overwrites). |
| `MigrateClients` | `true` | Migra os clientes OAuth. Os clientes definidos na configuração prevalecem sempre e os clientes existentes são ignorados |
| `MigrateRefreshTokens` | `false` | Inclui os tokens de atualização ativos. Exige `SourceGrantKeysAreUnhashed` |
| `SourceGrantKeysAreUnhashed` | `false` | Declara que `PersistedGrants.Key` de origem guarda os identificadores textualmente. Só é verdade num fork com um armazenamento de concessões personalizado |
| `Source:ConnectionString` | *(nenhuma)* | Ligação ao SQL Server do Duende de origem |
| `MaxDegreeOfParallelism` | `32` | Concorrência de escrita limitada para as passagens de grande volume (utilizadores, associações de início de sessão externo, MFA, tokens de atualização). Reduza-a para contas pequenas ou propensas a limitação; `1` é totalmente sequencial |
| `LeaseWaitMinutes` | `10` | Executor alojado: desiste de aguardar pela liderança do cluster ao fim deste tempo; um reinício posterior volta a tentar |
| `StartupDelaySeconds` | `30` | Executor alojado: atraso antes de iniciar, para que os serviços de inicialização de dados terminem e o arranque não seja bloqueado |

## Idempotência e passagens delta {#idempotency--delta-sweeps}

Todas as passagens são idempotentes (ignorar se já existir, IDs de MFA determinísticos), pelo que a migração pode ser
executada de novo com segurança. Uma execução parada entre a escrita da linha de um utilizador e do seu índice de email deixa esse utilizador impossível de encontrar por email até à execução seguinte, que o indexa.
Execute-a dias antes da transição e depois incremente `Version` para uma passagem delta
final perto da transição, de modo a apanhar os utilizadores registados entretanto. Os registos existentes são ignorados
(ou atualizados com `Upsert`), nunca duplicados.

Execute uma migração de cada vez: nem a CLI ao lado do executor alojado, nem duas execuções da CLI. Uma execução que descubra que outra acabou de escrever a linha de um utilizador retira os fatores que escreveu para esse utilizador, que são também os da outra execução. A sua passagem de MFA volta a copiá-los, mas, se a sua passagem de utilizadores falhar, o utilizador fica com a MFA ativa e nenhum fator.

### O que uma nova execução com `Upsert` substitui {#what-an-upsert-rerun-overwrites}

Para um utilizador que já está no destino, uma nova execução com `Upsert` substitui o registo do utilizador por um construído a partir da origem. Nada é combinado, pelo que se perde tudo o que tenha sido alterado aqui desde então:

- **Palavra-passe**: o hash da origem. Uma palavra-passe definida ou reposta aqui desaparece, e um utilizador sem palavra-passe na origem fica sem nenhuma. Uma alteração de palavra-passe ou de claims ainda à espera da confirmação do endereço é descartada.
- **Selo de segurança**: o da origem, ou um novo onde a origem não tem.
- **Bloqueio e tentativas falhadas**: o fim do bloqueio, se o bloqueio se aplica e o número de inícios de sessão falhados são os da origem, pelo que um bloqueio feito aqui é levantado.
- **A desativação é anulada**: o utilizador fica ativo, a menos que a origem tenha `IsBlocked` ou `IsDeleted` marcado para ele.
- **A eliminação por SCIM é anulada**: a marca de eliminação é removida, tal como o id externo e o registo de qual cliente SCIM criou o utilizador, pelo que esse cliente deixa de o ver nos endpoints SCIM de todo o inquilino.
- **Correio e respetiva confirmação**: o endereço e `EmailConfirmed` da origem. Uma conta que espera que um [endereço alterado](scim#a-change-of-address) por um diretório seja comprovado continua à espera, a menos que a origem tenha o último endereço para o qual foi comprovada.
- **Campos de perfil**: nome próprio, apelido, empresa, id de organização e atributos personalizados são os das colunas e claims da origem, pelo que um atributo acrescentado aqui é removido. O telefone, a sua confirmação e a alteração de palavra-passe obrigatória são também os da origem. A localidade (locale) e a hora do último início de sessão são apagadas, e a data de criação é o `DateCreated` da origem, ou a hora da execução.
- **Funções**: as de `AspNetUserRoles` na origem. Uma função atribuída aqui é retirada, e uma retirada aqui volta.
- **A reposição da MFA é anulada**: para um utilizador com a autenticação de dois fatores ativa na origem que não registou aqui nenhum fator desde a reposição, a chave do autenticador e os códigos de recuperação da origem são escritos novamente e a MFA é ativada. Um código de recuperação já usado aqui volta a funcionar.

A MFA continua ativa para um utilizador com um fator confirmado aqui, os inícios de sessão externos acrescentados aqui mantêm-se e a execução não escreve associações a organizações.

Uma nova execução com `CreateOnly` depois dessa reposição também volta a escrever esses fatores, mas deixa a MFA desativada, e configurar uma aplicação de autenticação passa a receber `409`. Reponha novamente o utilizador para os remover.

Um utilizador eliminado aqui já não está no destino, pelo que uma nova execução, em qualquer dos modos, o cria outra vez.

**Não volte a executar a migração depois da entrada em produção.** Se tiver de o fazer, desative primeiro na origem os utilizadores que aqui estão desativados ou eliminados: marque `IsBlocked` ou `IsDeleted` onde a origem tenha essas colunas, ou retire-os da origem, o que deixa o registo deles aqui como está.

## O que NÃO é migrado {#what-is-not-migrated}

- **Tokens de atualização ativos, com o Duende de origem.** O `DefaultGrantStore` do Duende nunca persiste um
  identificador de token de atualização: `PersistedGrants.Key` guarda `base64(SHA-256(handle + ":" + grantType))`, e
  o identificador apresentado volta a passar por hash na pesquisa. Por isso, o identificador não pode ser recuperado
  da base de dados de origem, e as linhas migradas nunca poderiam ser resgatadas, o que é pior do que não as migrar,
  porque o relatório conta-as como criadas e a avaria só se manifesta na primeira renovação de token depois da
  transição. Planeie a transição contando com um novo início de sessão, ou execute uma camada de leitura dupla durante o período
  de transição. `SourceGrantKeysAreUnhashed` existe apenas para um fork cujo armazenamento de concessões persiste os
  identificadores textualmente, e esse fork também fica responsável por converter `PersistedGrants.Data` da forma
  `RefreshToken` do Duende para `RefreshTokenData`.
- **Tokens e grupos SCIM**, **aprovisionamentos de utilizadores**: não têm equivalente no Duende; começam vazios. Se a sua aplicação já tiver as pessoas migradas, tem de responder a `/try` para elas com `alreadyExists: true`, ou um primeiro aprovisionamento falhado elimina a respetiva conta na aplicação (veja [Aplicações que o utilizador já tinha](provisioning#apps-the-user-already-had)).
- **Chaves de assinatura**: não automatizadas. Para manter os tokens existentes válidos durante a transição, exporte a
  chave de assinatura RSA do Duende e importe-a na tabela `SigningKeys` perto da transição.

## Estratégia de transição {#cutover-strategy}

Está a atualizar uma implementação em que uma execução de migração anterior não terminou? Leia primeiro [Antes de atualizar](#before-you-upgrade-finish-an-unfinished-migration).

1. Implemente sem ativar (`Enabled=false`).
2. `Enabled=true, DryRun=true` → reinicie → reveja o relatório em `/admin/migration/status`.
3. `DryRun=false` → reinicie → verifique se o marcador é `Completed` + teste alguns inícios de sessão por amostragem.
4. Incremente `Version` para a passagem delta final e depois aponte os clientes/BFFs para o Authagonal. **Conte com
   um novo início de sessão obrigatório**, ver acima.
5. Monitorize; a reversão consiste em apontar de novo para a implementação do Duende, que ficou intacta.

## Importação de utilizadores NDJSON {#ndjson-user-import}

Uma segunda origem de importação, independente, no mesmo pacote `Authagonal.Migration`: um ficheiro NDJSON plano
(um objeto JSON por linha) em vez de uma ligação a uma base de dados ativa, e apenas utilizadores, sem clientes,
funções, âmbitos nem configuração de federação. Foi criada para migrar a tabela de utilizadores própria de uma aplicação
legada (um armazenamento ASP.NET Identity feito à medida, uma tabela Rails/Devise exportada para bcrypt, uma aplicação
Node com scrypt, ...), para que as pessoas continuem a iniciar sessão com a palavra-passe antiga enquanto esta é
convertida de forma transparente para PBKDF2 nativo no seu início de sessão seguinte bem-sucedido, o mesmo mecanismo de conversão
diferida em que se apoia o importador do Duende acima.

### Esquema dos registos {#record-schema}

Um objeto JSON por linha. `email` é o único campo obrigatório; todos os outros campos são opcionais. **Campos de nível
superior desconhecidos fazem falhar essa linha** (estrito por predefinição), a menos que seja passado
`--AllowUnknownFields true`.

| Campo | Tipo | Notas |
|---|---|---|
| `email` | string | Obrigatório. Tem de ser um endereço de email plausível. Chave de duplicados sem distinção entre maiúsculas e minúsculas. |
| `username` | string | Sem coluna própria em `AuthUser`; guardado em `CustomAttributes["username"]`. |
| `givenName` | string | → `AuthUser.FirstName` |
| `familyName` | string | → `AuthUser.LastName` |
| `displayName` | string | Sem coluna própria; guardado em `CustomAttributes["displayName"]`. |
| `emailVerified` | bool | → `AuthUser.EmailConfirmed`. Predefinição `false` quando está ausente. |
| `passwordHash` | string | → `AuthUser.PasswordHash`, guardado **textualmente**. Qualquer formato que `PasswordHasher` reconheça no início de sessão (bcrypt `$2a$`/`$2b$`/`$2x$`/`$2y$`, ASP.NET Identity V3, scrypt `$s2$`) é verificado sem alterações e a partir daí atualizado para PBKDF2 nativo. Não é inspecionado além de não estar vazio; um hash malformado simplesmente falha a verificação no início de sessão, tal como aconteceria fora da migração. Omita-o para utilizadores apenas com SSO / sem palavra-passe. |
| `roles` | string[] | → `AuthUser.Roles` |
| `organizationId` | string | → `AuthUser.OrganizationId` |
| `attributes` | objeto (string→string) | Fundido em `AuthUser.CustomAttributes` |
| `phoneNumber` | string | → `AuthUser.Phone` |
| `disabled` | bool | → `AuthUser.IsActive = !disabled`. Ativo por predefinição quando está ausente. Desativar uma conta existente também termina as ligações que lhe foram enviadas, ver abaixo. |
| `createdAt` | string (ISO 8601) | → `AuthUser.CreatedAt`. Predefinição: a hora da importação, quando está ausente. |
| `externalId` | string | → `AuthUser.ExternalId`, o mesmo campo que o importador do Duende preenche com o ID de utilizador da base de dados de origem. |

Quando `--OnDuplicate update` desativa uma conta ativa (`"disabled": true`), as ligações de reposição de palavra-passe,
de convite e de verificação de email que lhe foram enviadas deixam de funcionar, e continuam mortas se a conta for
novamente ativada: a importação dá à conta um novo carimbo de segurança e remove os seus grants de reposição e de
convite. Importar de novo o mesmo registo não altera nenhuma das duas coisas. Só as ligações são terminadas; ao contrário da
desativação por um administrador, a importação não revoga os outros grants da conta, como os tokens de
atualização.

Ficheiro de exemplo (5 linhas):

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

O mesmo destino (Azure Table Storage) e a mesma barreira de PII em texto simples que a CLI do Duende acima: esta origem
escreve linhas `AuthUser` diretamente no Table Storage sem nenhum `IFieldCipher`/`IIndexTokenizer` registado pelo
anfitrião, pelo que se recusa a executar a menos que `--AllowPlaintextPii true` confirme que o destino não tem nenhum dos
dois configurado (ou, em alternativa, ligue `NdjsonUserImportEngine` ao contentor de DI do próprio anfitrião, onde esses
pontos de extensão são resolvidos). Ao contrário da CLI do Duende, não existe a barreira `--AllowPlaintextSecrets`: esta
origem nunca escreve sementes TOTP de MFA nem segredos de clientes OAuth, apenas campos do perfil do utilizador e um hash
de palavra-passe guardado textualmente.

### Opções {#options-1}

| Opção | Predefinição | Descrição |
|---|---|---|
| `--Input` | *(obrigatório)* | Caminho para o ficheiro NDJSON |
| `--Target:ConnectionString` | *(obrigatório)* | Cadeia de ligação do Azure Table Storage |
| `--DryRun` | `false` | Analisa e valida todas as linhas, resolve os duplicados face ao destino e produz o relatório completo, sem escrever nada |
| `--OnDuplicate` | `skip` | Como tratar uma linha cujo email (sem distinção entre maiúsculas e minúsculas) já corresponde a um utilizador existente: `skip` (deixa-o intacto, idempotente), `update` (funde os campos presentes na linha com o utilizador existente) ou `fail` (aborta a execução de imediato) |
| `--BatchSize` | `500` | Quantas linhas entre linhas de registo de progresso. Não é um mecanismo de escrita em lote; `IUserStore` não tem API em massa, pelo que cada importação/atualização continua a ser uma chamada ao armazenamento |
| `--AllowUnknownFields` | `false` | Aceita e ignora propriedades JSON de nível superior fora do esquema acima, em vez de fazer falhar a linha |
| `--ContinueOnError` | `false` | Termina com 0 mesmo que uma ou mais linhas não tenham passado a análise/validação. Não se aplica a `--OnDuplicate fail`, que aborta sempre a execução independentemente deste indicador |

### Resumo e códigos de saída {#summary-output--exit-codes}

O relatório é impresso em JSON: `TotalLines`, `Imported`, `Updated`, `Skipped`, `Failed` e as primeiras
20 `Failures` (`LineNumber` + `Reason`). As linhas em branco não são contadas em lado nenhum. Códigos de saída:

- `0`: sucesso (ou `--ContinueOnError true` com uma ou mais linhas falhadas)
- `1`: uma ou mais linhas não passaram a análise/validação, e `--ContinueOnError` não foi definido
- `2`: a execução foi abortada: `--OnDuplicate fail` encontrou um email existente

Uma opção obrigatória em falta ou um argumento que a ferramenta não compreende também sai com `1`, antes de se ligar a seja o que for.

### Idempotência {#idempotency}

A predefinição `--OnDuplicate skip` faz com que voltar a executar com um ficheiro inalterado não tenha qualquer efeito à
segunda vez: todas as linhas cujo email já existe são contadas como ignoradas e nada é escrito. `update` também pode ser
executado de novo com segurança (volta sempre a aplicar os mesmos campos); `fail` destina-se a uma importação única que
nunca deve colidir silenciosamente com contas existentes.

### O que NÃO é importado {#what-is-not-imported}

- **Funções, âmbitos, clientes OAuth, configuração de federação.** Esta origem trata apenas de utilizadores: consulte o
  importador do Duende acima se também precisar destes elementos.
- **Credenciais de MFA, associações de início de sessão externo.** Não fazem parte do esquema; adicione-os através dos fluxos padrão de
  configuração de MFA / SSO depois da importação.
