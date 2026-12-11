# Status atual do TeamForge

**Atualização posterior do código-fonte de 11 de dezembro de 2026 (não é uma versão publicada):** [#1143](https://github.com/Eun-si123/teamforge-unity-collab/issues/1143) continua aberta. O código e os testes atuais cobrem estes fluxos de trabalho distintos:

| Ação comum no Unity | Escopo atual | Escopo verificado |
| --- | --- | --- |
| Editar uma instância existente e salva de um Prefab | As alterações no nome, na caixa de seleção de ativação e em Tag/Layer/Static podem ser compartilhadas e registradas como sobrescritas de propriedades. Sem usar Unpack, somente a raiz mais externa pode ter seu pai ou sua ordem alterados, ou ser excluída. A criação nativa de novas instâncias, a edição no Prefab Mode e a recuperação de alterações em andamento após uma falha do Editor não estão incluídas. | Os testes EditMode de [#1170](https://github.com/Eun-si123/teamforge-unity-collab/pull/1170) em três versões do Unity cobrem a alteração de nome como sobrescrita, a rejeição de mudanças de posicionamento em elementos internos e a aplicação de exclusões pendentes com o filho ou a raiz primeiro. |
| Excluir a raiz salva de um Prefab compartilhado quando um convidado adicionou um filho localmente | O TeamForge recusa a exclusão antes de remover os GameObjects filhos adicionados localmente, tanto na aplicação em tempo real quanto na atualização de estado. A operação bloqueada não é repetida automaticamente, e nem toda alteração não publicada de componentes ou propriedades está protegida. | Os testes EditMode de [#1171](https://github.com/Eun-si123/teamforge-unity-collab/pull/1171) em três versões do Unity cobrem os dois caminhos sem Primitive Template Sync e uma nova tentativa após a remoção do objeto adicionado localmente. |
| Compartilhar uma hierarquia grande ou um instantâneo dos movimentos para quem entra mais tarde | Editores que negociaram suporte a mensagens em partes podem enviar o estado inicial da hierarquia e receber instantâneos da hierarquia ou dos Transform que não cabem em uma só mensagem. Há limites separados para registros e bytes. Compatibilidade e entrada na sincronização de Collider continuam sendo avaliadas separadamente: nem toda cena grande tem entrada garantida. | [#1166](https://github.com/Eun-si123/teamforge-unity-collab/pull/1166), [#1168](https://github.com/Eun-si123/teamforge-unity-collab/pull/1168): foram verificados o encaminhamento de mensagens no Unity e a entrada tardia no servidor, mas não o fluxo completo de uma cena grande com dois editores em PCs físicos. |

São resultados do código no branch principal e de testes automatizados, não uma atualização do pacote r11 nem uma nova validação em campo com dois PCs. O registro anterior abaixo documenta a capacidade da época, não o limite atual da hierarquia transmitida em partes.

> Atualização do código de 11/12/2026 (não é uma nova versão): #1153 compartilha entre Editores a caixa de ativação de um GameObject e a mantém na recuperação persistente; #1155 recusa um Editor de Hierarchy antigo que não consegue representar um objeto inativo. Com #1154 e #1157, uma Scene salva real com até 512 Box/SphereColliders pode entrar na colaboração de Collider; antes, cerca de 250 Colliders ou cerca de 1.200 objetos renderizados já eram recusados. #1156 permite que uma Session compartilhe movimentos de cerca de 1.500 objetos diferentes em vez de 512 e eleva o checkpoint persistente para 8 MiB. Uma Scene com mais de 2.048 GameObjects ainda não pode entrar na colaboração de Collider, porque a sincronização de Hierarchy comporta no máximo 2.048 por Session. Evidência: apenas testes Node e Unity CI com um Editor e peers Node. Esta atualização prevalece sobre o texto antigo abaixo. Status: FIELD BLOCKED. [STATUS.md](STATUS.md)

> Atualização do código de 10/12/2026 (não é uma nova versão): os candidatos de integração M1–M5 #620 e #817 foram fechados sem merge (05/12 e 08/12/2026), então o main não tem transição M4→M5 em execução; um Coordinator que já executa uma Session M4 persistente ainda recusa a mudança de Baseline durante essa sessão. Desde o #1124 (mesclado em 10/12/2026), o fluxo Host empacotado do Unity no main ativa o M1–M4 por padrão e, ao publicar uma Baseline alterada, move o armazenamento de Session anterior para um arquivo sem apagar nada; o r11 não inclui essa mudança, e ainda não há evidência com dois Editores Unity nem com PCs físicos. Não há pacote novo desde o r11 (21/11/2026) nem teste com dois PCs Windows físicos desde o r10 (04/11/2026). O #1144 amplia esse fluxo ativado por padrão: a criação compartilhada de Cube/Sphere agora também funciona em projetos URP e HDRP, um Cube/Sphere criado sob um pai compartilhado é compartilhado com a camada do pai, valores de Collider até ±100.000 são aceitos e um Editor entra automaticamente na colaboração de Collider ao se conectar com uma Scene salva. Uma cópia feita no Unity cujo material ou Collider difere do padrão aceito fica no editor local, em vez de ser enviada aos outros Editores como um objeto vazio. Nesse estágio, outras formas primitivas, a inserção de instâncias de Prefab com as ferramentas nativas do Unity e a edição de várias Scenes ainda não eram compatíveis. Evidência: apenas Unity CI com um Editor e peers Node. Esta atualização prevalece sobre o texto antigo abaixo. Status: FIELD BLOCKED. [STATUS.md](STATUS.md)

> Atualização do código de 26/11/2026 (não é uma nova versão): #643 corrige a reaquisição do bloqueio Transform; #617 e #618 reforçam a validação de evidências físicas. As três PRs foram integradas à main. r11 contém M1–M4, inclusive a recuperação SQLite opcional, e passou na validação automática do ZIP exato; r10 permanece inalterado. Os testes das novas funções em dois Editors Windows físicos, da identidade do ZIP instalado e de longa duração ainda não foram executados. M5 está parcialmente implementado: prévia das alterações salvas do Host #586 e revisão assinada da atualização do Guest #578. A integração #620 continua como rascunho não integrado; a transição M4→M5 durante a execução e a sincronização ao vivo de Prefabs arbitrários não estão completas. Esta atualização prevalece sobre a tradução histórica abaixo. Estado: FIELD BLOCKED. [STATUS.md](STATUS.md)

> **Atualização do código-fonte em 22/11/2026 (não é uma nova versão):** Os PRs #578, #611, #610, #613 e #608 foram mesclados à main. O #612 também foi mesclado e o #607, sobre edição nativa no Unity, permanece como rascunho. A sincronização em tempo real de Prefabs externos e os testes com dois computadores Windows ainda não foram concluídos. O ZIP r11 publicado não mudou; o estado segue **FIELD BLOCKED**. Consulte o [status atual em inglês](STATUS.md).

> **r11 release update (2026-11-21):** [r11 Windows test ZIP](https://github.com/Eun-si123/teamforge-unity-collab/releases/tag/v0.5.1-prealpha-wp5.1-r11) passed exact ZIP validation, but new M1–M4 functions have NOT passed two-physical-PC Windows tests; **FIELD BLOCKED** remains. The text below is a dated translation snapshot; refer to the [current English STATUS](STATUS.md) for up-to-date claims.

[English](STATUS.md) · [Como funciona](HOW_IT_WORKS.pt-BR.md)

_Esta tradução de prévia foi comparada com o `STATUS.md` canônico em inglês de 2026-11-20. Para evidências detalhadas, Issues e decisões atuais, a versão em inglês é a referência._

**Atualização do código em 2026-11-20:** M4 (#572) integrou a recuperação opcional de Session via SQLite. Os testes r9/r10 em dois PCs Windows reais para colaboração básica e reconexão já foram feitos e relatados como PASS; não testaram M4. O pacote r10 publicado segue intacto e o estado é **FIELD BLOCKED**.


> **Prévia pública inicial: não use o TeamForge como única cópia ou único mecanismo de recuperação de um Unity Project importante.** Mantenha backups e prefira Projects de teste descartáveis.

> **2026-10-20 r9 field evidence:** Published r9 passed exact-release validation; user-reported two-PC basic collaboration and Guest reconnect PASS. Full recovery/negative field gate remains BLOCKED. [Current detail](https://github.com/Eun-si123/teamforge-unity-collab/blob/main/docs/STATUS.md).
> **2026-11-04 r10 user-reported two-PC field signal (not a package certification):** Basic Host/Guest collaboration, receive/reconnect, access-code rejection and one long destination were reported PASS; separate installed ZIP hashes were **not** checked on both machines. The published r10 ZIP passed [automated Exact Release Validation #41630492102](https://github.com/Eun-si123/teamforge-unity-collab/actions/runs/41630492102), but an actual Guest Wi-Fi/NIC outage was **NOT RUN** ([#457](https://github.com/Eun-si123/teamforge-unity-collab/issues/457)) and repeated Launcher startup exposed a defect (fixed in later source [#456](https://github.com/Eun-si123/teamforge-unity-collab/pull/456), **not** in r10). Full field readiness is **FIELD BLOCKED**. [Dated evidence](PHYSICAL_FIELD_EVIDENCE_2026-11-04_R10.md).

## Resumo atual

- Linha do produto: `0.5.1`
- Source lineage: `0.5.1-wp5.1-path-resilience`
- Candidato publicado mais recente: `v0.5.1-prealpha-wp5.1-r11`
- Source commit do r11: `5868efe02975aa94b2acd79f5dec39a7b830aa26`
- ZIP Windows: `Unity-TeamForge-0.5.1-WP5.1-path-resilience-candidate-r11-win-x64.zip`
- SHA-256: `28774bccb9fb20da0d72fce38d9bab7645dac1b876de182fbd33ee421170a989`
- Alvo: Windows x64
- Prontidão de release: **FIELD BLOCKED**
- Linha Unity: `6000.3` (Editor de teste registrado: `6000.3.21f1`)
- Realtime / Project Transfer / Project Manifest: **v1**

## Integração M1 no código-fonte: edição compartilhada de Collider

M1 exige ativação explícita no código-fonte e não está no ZIP r10 publicado. Compartilha trigger, center e size/radius de BoxCollider/SphereCollider em Scenes salvas sem Prefab pelo caminho real: verificação dos bytes Scene/meta assinados → Server Authority → WebSocket → Unity Editor. Após a admissão inicial, edições contínuas sem salvar usam o ledger do servidor, revision/history comuns e o lock de GameObject. A janela Collider Collaboration oferece Undo/Redo condicional das próprias alterações e uma caixa de recuperação para revisar e reenviar explicitamente valores locais não confirmados. Commit do servidor, relatório de aplicação do Editor e gravação em disco são estados separados.

As evidências têm quatro etapas. **Implementação**: M1 foi integrado à main pelo [PR #533](https://github.com/Eun-si123/teamforge-unity-collab/pull/533). **Validação automática**: os testes reais de Node WebSocket passaram. **Integração Unity**: o [CI da fonte exata](https://github.com/Eun-si123/teamforge-unity-collab/actions/runs/43329700733) validou edição de Collider, Undo condicional e reconexão com um Editor real e um peer Node em três versões de Unity; Unity local neste Linux continua NOT RUN. **Pacote e Windows físico**: o teste com dois Editors físicos e um novo pacote segue **NOT RUN**. O ZIP r10 publicado não mudou e o estado segue **FIELD BLOCKED**. Adição/remoção M2 [#559](https://github.com/Eun-si123/teamforge-unity-collab/pull/559) e correção de entrada tardia [#565](https://github.com/Eun-si123/teamforge-unity-collab/pull/565) foram integradas à main em 2026-11-18 como função de código-fonte opt-in, desativada por padrão. O CI com um Editor real e peer Node passou em três versões Unity; dois Editors físicos e novo pacote seguem **NOT RUN**. O r10 publicado não inclui M1/M2. Em 2026-11-19, o M3 de criação/remoção compartilhada de Cube/Sphere nativos foi integrado à main pelo PR #569 como código-fonte opt-in. CI com um Editor real e Node peer passou nas três versões Unity (40 checks PR). Dois Editors físicos e pacote novo seguem NOT RUN; r10 publicado não inclui M3, estado FIELD BLOCKED.

Limites: uma Scene por Session, 128 Sessions mantidas em memória, 512 Colliders/1536 propriedades e valores finitos ±100/0–100. Campos não suportados ficam locais. Adicionar/remover Components, Prefabs e excluir o proprietário de um Collider admitido ou seus ancestrais exigem M2 e são recusados neste caminho M1 ativo. Os editores devem negociar e ingressar na capacidade compatível. O ledger permanece na memória após todos os peers desconectarem, mas **é perdido ao reiniciar o servidor quando M4 não está habilitado**. O modo M4 opcional agora integrado grava o estado confirmado da Session no SQLite. Dois Unity Editors, late join de três pessoas, salvar/reabrir, oito Editors por uma hora e o artefato Windows exato seguem como validações separadas. M2/M3/M4 já foram integrados ao código; os testes físicos dos novos recursos permanecem separados. Consulte o [STATUS em inglês](STATUS.md) e a [configuração](../server/README.md).

## Publicação r8 e limites das evidências

r8 foi publicado em 2026-10-10 e inclui as correções do PR #209 para verificar a disponibilidade do Direct Seed, reabrir Existing-Active com identidade validada e rejeitar raízes de projeto aninhadas. O ZIP publicado passou na Windows Exact Release Validation (execução 38019297086), mas **r8 ainda não foi testado em dois PCs Windows físicos**; o estado continua **FIELD BLOCKED**. Os resultados r7 abaixo são históricos, não evidência de campo para r8. PR #217 e PR #219 foram integrados depois e não estão no ZIP r8.

## Limite de evidência do r7

O r7 foi publicado em 2026-10-03 a partir do commit d88ca4c41ecf1f9cc7aa5d349960f407f158ce9a e depois passou na **Exact Release Validation** do Windows. A automação baixou novamente o ZIP do Release, verificou o SHA-256 e todos os hashes do release manifest, fez uma extração nova em caminho com caracteres coreanos e espaços a partir de outro diretório de trabalho e validou Runtime/Node empacotado, comportamento fail-closed do Launcher, Windows path resilience e junctions reais.

Isso é **evidência automatizada do pacote exato**. Em um teste físico posterior com Host r6 e Guest r7 exato, o Guest reutilizou o managed root existente sem `destination_contains_unmanaged_content`; depois de alterar o perfil da LAN confiável do Host de Public para Private, o fluxo avançou por Publisher trust, Project receive e abertura do Unity até uma conexão do TeamForge relatada pelo usuário. Ainda não comprova r7 exato nos dois PCs, onboarding UAC novo sem elevação, fallback da porta Seed nem recuperação física de Project identity após perda anormal do processo. Por isso permanece FIELD BLOCKED.

A evidência física do r5 de 2026-08-31 continua válida para os cenários realmente executados: reconnect, late join, receive/resume, long path, lock contention e Seed `5091`/transferência. Publicar r7 não altera os bytes nem os resultados históricos do r5.

## Bloqueios posteriores de r7-on-Host e novos testes com r8

Testes físicos posteriores revelaram `baseline_unavailable` mesmo com o Host mostrando Ready sem um Direct Project Peer disponível, uma `DirectoryNotFoundException` de caminho longo ao abrir um Project verificado existente. A revisão do Source também identificou o risco de UUIDs aninhados ao selecionar a pasta de um Project como Projects root.

A PR #209 foi integrada à `main` em 2026-10-08; suas correções estão **incluídas no ZIP r8 publicado**. O r8 passou na Windows Exact Release Validation (execução 38019297086), mas falta repetir os testes em dois PCs Windows físicos: retirar Ready quando o Direct Seed desaparece, reabrir Existing-Active pelo caminho curto e rejeitar um diretório Project UUID como Projects root. A causa original da perda do Seed ainda não foi confirmada. O PASS misto r6/r7 anterior mantém apenas seu escopo original; o status permanece **FIELD BLOCKED**.

[PR #209](https://github.com/Eun-si123/teamforge-unity-collab/pull/209) · [English evidence/status](https://eun-si123.github.io/teamforge-unity-collab/status/#later-r7-on-host-blockers-now-packaged-for-r8-retest)

## Escopo atual

Presence, Selection, sincronização Transform, lock/ownership básico, operações Same-Scene Hierarchy suportadas, Project transfer P2P direto, UX de diagnóstico/recuperação e Windows path resilience estão implementados ou em estabilização. O r7 também inclui Windows firewall onboarding pós-r5, fallback de Seed port ocupado/indisponível, Windows Project identity crash recovery, diagnósticos adicionais e feedback SceneView `TeamForge · Locked by <owner>`.

Sincronização Component/Inspector geral, Prefab/Asset geral e NAT traversal/relay automático de Internet ainda não são suportados. A persistência opcional M4 está implementada no código, mas ainda não foi testada em dois Editors físicos ou novo pacote.

## Validação física restante

1. Extrair o **r11 exato** em dois PCs Windows limpos e testar Firewall onboarding/UAC, regras estreitas em Private + `LocalSubnet` e seu lifecycle.
2. Forçar indisponibilidade/conflito da Seed port preferida; confirmar que o endpoint anunciado após fallback é realmente alcançável, além de Host Stop/Start e Fresh Guest transfer.
3. Simular perda anormal do processo durante Project identity e confirmar recovery segura, mantendo fail closed para identidades ambíguas/conflitantes.
4. Executar Fresh Host → Fresh Guest → Unity realtime smoke e confirmar que o feedback de foreign lock é claro e desaparece após release/takeover.
5. Manter #182 como observação de CI intermitente sem escondê-la com retry/skip; #79 continua como follow-up de UX para movimento SceneView transitório.

## Fontes canônicas

Detalhes de capacidades, blockers e evidências: [English STATUS](STATUS.md); seleções exatas: [`release-contract.json`](../release-contract.json); identidade dos bytes publicados: [`builds/README.md`](../builds/README.md) e SHA-256 do GitHub Release.
