# Recuperação pós-patch do POE2Radar

Guia para quando uma atualização do Path of Exile 2 quebra o overlay. Foi escrito a partir da
recuperação do patch de 2026-11 (v0.19.0 e v0.19.1). `CLAUDE.md` traz a arquitetura; este arquivo traz
o procedimento e as armadilhas.

**Regra principal:** nunca presuma um deslocamento uniforme. Valide cada campo por sonda, com o jogo
aberto. Muitas falhas são silenciosas: o overlay abre sem erro e só deixa de mostrar dados.

## Antes de começar

1. Veja se já existe versão oficial que cubra o patch:
   `curl -s "https://api.github.com/repos/Sikaka/POE2Radar/releases?per_page=3"`.
   Se existir, compare antes de refazer o trabalho. Este repositório tem correções próprias.
2. Confirme que o jogo está aberto (`tasklist | grep -i pathofexile`) e **com o personagem dentro de uma
   área**, não na tela de login ou de seleção.
3. Compile: `dotnet build POE2Radar.slnx -c Release -v q`.
4. As sondas ficam em `src/POE2Radar.Research/bin/Release/net10.0-windows/POE2Radar.Research.exe`. Elas só
   leem memória, e rodar sem administrador funcionou em 2026-11.

## Sintoma → por onde começar

| Sintoma | Causa provável | Começar por |
|---|---|---|
| "Pattern matched but no slot resolved" ou overlay não abre | Cadeia até `LocalPlayer` quebrada | Etapa 1 |
| Nenhum padrão encontrado | AOB mudou | Etapa 1 (`--recover` usa AOB relaxado) e `--aob` |
| `/state` com área ou nível errados, entidades ou terreno vazios | Campos de `AreaInstance` | Etapa 2 |
| Mapa não aparece, textos ou preços somem | Layout de `UiElement` | Etapa 4 |
| Atlas sem nada e sem erro | Índice do painel ou campos do nó | Etapa 5 |
| Monstros sem raridade, modificadores ou vida | Campos de componente | Etapa 6 |

## Procedimento

Todos os offsets ficam em `src/POE2Radar.Core/Game/Poe2Offsets.cs`. Depois de cada mudança, recompile antes
de rodar a sonda seguinte: as sondas usam os valores compilados.

### Etapa 1: cadeia principal

`--recover` mostra os valores de `AreaInstanceData` e `LocalPlayer`, além de candidatos para `AreaInfoPtr`.
Aplique só o que confirmou a cadeia: `LocalPlayer`, `ServerDataPtr` (fica 0x20 antes de `LocalPlayer`) e
`AreaInfoPtr`.

⚠ Os valores "re-based" de `AwakeEntities`, `SleepingEntities` e `TerrainMetadata` são apenas palpite. Em
2026-11 ele sugeriu +0x08, e o real era +0x28. Eles podem ser aplicados só para a etapa 2 conseguir rodar.

### Etapa 2: campos que não acompanham o bloco

`--verify-fields` só funciona depois que a cadeia resolve. Ele localiza por formato os mapas de entidades, o
terreno (linha `CONSISTENT`), `UiRoot` e `Camera`.

- **AreaLevel e AreaHash:** ele não escolhe por você. Mantenha a distância até `AreaInfoPtr`, que tem sido
  estável (+0x24 para o nível, +0x7C para o hash), e confira no dump do cabeçalho.
- **AreaHash** só está provado quando o valor fica estável na área e **muda** ao trocar de área.

### Etapa 3: subsistemas

Rode `--chain`, `--info`, `--vitals`, `--league`, `--inventory --inv 1` e `--tiles`. O nome do personagem, os
itens reais e a liga devem aparecer corretamente. `--find-entities` confirma os mapas de entidades.

### Etapa 4: interface

`--find-map`, `--ui-textscan` e `--ui-parentscan` não pedem interação. `--map-watch` pede que alguém alterne
o mapa no jogo. Confirme `Flags` com `--eldump <endereço do elemento> --span 0x400`: o valor em `+0x168`
deve parecer `0x00502EF1`.

Há painéis localizados por índice ou impressão digital de flags (`AtlasPanel`, `Runeforge`, `GroundLabels`).
Eles podem mudar mesmo quando o layout de `UiElement` fica igual.

### Etapa 5: Atlas (peça para abrir o Atlas no jogo)

1. `--atlas-gates`: a linha `child[N]` deve estar visível e ter **18 filhos**. Se não estiver, procure na lista
   de filhos visíveis um com 18 filhos e ajuste `AtlasPanel.UiRootChildIndex`.
2. `--atlas-graph`: localiza as coordenadas de grade e as conexões, mesmo que tenham mudado.
3. `--atlas-gridscan --grid 0x<GridPos>`: a seção `nodeData status vs element Flags` cruza o status com as
   flags do nó. O offset certo é o que dá pares iguais, como `03,03` e `13,13`, **sem divergência**.
4. `--atlas-marker`: deve achar exatamente 1 marcador, com o `CurrentMarkerNodePtr` compilado.
5. `--atlas-resolve` com o cursor sobre um nó: confirma a linha de conteúdo (`AtlasNode.Content`).
6. Se o `GridPos` mudou e o Atlas vem com nós sem posição/nome: `--atlas-classes` (acha a classe real do nó e o
   `GridPos`) e depois `--atlas-fields --grid 0x<GridPos>` (re-fixa todos os demais campos por formato).

### Etapa 6: monstros (precisa de uma área com monstros)

No hideout, `--rarity` não conclui nada. Em um mapa, rode `--rarity`, `--mods` e `--validate`. **Esta etapa e a
mudança do AreaHash não foram confirmadas por sonda em 2026-11.** Elas ainda aparecem como ⚠ em
`Poe2Offsets.cs`, então confira primeiro se a situação mudou.

### Etapa 7: teste do overlay

Rode de uma cópia, para não mexer na configuração do usuário nem iniciar com o auto-flask armado. A chave é em
**camelCase**:

```bash
mkdir -p "$SP/config" && cp -r src/POE2Radar.Overlay/bin/Release/net10.0-windows/. "$SP/"
echo '{"autoFlaskEnabled": false}' > "$SP/config/radar_settings.json"
```

Consulte `http://localhost:7777/state`, `/entities` e `/api/atlas`. Confirme `"autoFlask":false` na resposta.

- Só uma instância consegue usar a porta 7777. Verifique se o overlay do usuário está aberto antes de testar.
- O desenho só aparece com o jogo em foco, então a confirmação visual depende do usuário.

## Armadilhas já encontradas

### Rótulos que não refletem o valor lido

Confie nos valores e nos resultados, não nos textos fixos das sondas:

| Sonda | Texto enganoso | Realidade em 2026-11 |
|---|---|---|
| `--find-map` | `[+0x180]` nas flags | O valor impresso vem de `Flags` (`+0x168`) |
| `--atlas-probe` | Seções `[3]` e `[6]` com `+0x118`, `+0x130`, `+0x180`, `+0x288` | Offsets antigos; vale `Poe2Offsets.cs` |
| `--inventory` | `ServerData(+0x580)`, `LocalPlayer(+0x5A0)` | Eram `+0x5B8` e `+0x5D8` |
| `--atlas-marker` | "+0x300" | Usa `CurrentMarkerNodePtr` (`0x2F0`) |
| `--atlas-graph` | `DRIFT` nas conexões | Compara com o GameHelper2, não com o nosso valor |
| `--atlas-graph` | `mapId 'Map.' read: 0/200` | Testa o antigo `+0x2A0`; o real é `DataMapId` (`0x2B0`) |

### Coisas que parecem bug e não são

- `/state` com `inGame:false` logo ao iniciar: é consulta antes do primeiro ciclo. Espere alguns segundos.
- `--atlas-gates` com `MapCode=79/866`: a resolução é limitada a 80 nós por leitura e completa aos poucos.
- Lobos e invocações como `Other`, com `hp 0/0` e `NonMonster`: são classificados de propósito como não combatentes.
- `/api/atlas` com "Current-region map set not located": o catálogo continua válido.

### Falhas silenciosas

- **Índice de painel desatualizado** parece "Atlas fechado": 0 nós e nenhum erro.
- **`AreaInfoPtr` errado** ainda pode apontar para um objeto válido (`WorldAreas.dat`, não a linha da área).
- **`DataStatus` errado** pode marcar tudo como concluído e esvaziar o Atlas com `atlasHideCompleted`.
- Um histograma bonito não prova um offset. Em 2026-11, `+0x2CC` parecia ser o status e estava errado.
  Procure uma segunda fonte independente.

### Limitações das sondas e do ambiente

- `--atlas-gates` lança exceção quando lê 0 nós; a linha `GATE1`, que vem antes, continua sendo útil.
- `--atlas-gridscan` sem `--grid` usa o `GridPos` compilado e diz "no class matched" se ele estiver errado.
- Sondas de Atlas podem rodar com ele fechado, mas `gate HierarchicallyVisible = False` indica isso.
- Python não está instalado nesta máquina.
- `publish.ps1` falha pela ferramenta Bash por causa da política de execução. Rode pela ferramenta PowerShell.
- `publish.ps1` falha se o overlay estiver rodando de `publish\`, pois o arquivo fica travado.

## Valores por patch

Referência para perceber padrões. Note que alguns campos **voltaram** a valores antigos em 2026-11.

| Campo | 2026-09-05 | 2026-11 | 2026-12 (PoE2 1.0) |
|---|---|---|---|
| `InGameState.UiRoot` | `0x300` | `0x300` | `0x318` |
| `InGameState.Camera` | `0x378` | `0x378` | `0x338` |
| `AreaInstance.AreaInfoPtr` | `0x098` | `0x0A0` | `0x0A8` |
| `AreaInstance.CurrentAreaLevel` | `0x0BC` | `0x0C4` | `0x0CC` |
| `AreaInstance.CurrentAreaHash` | `0x114` | `0x11C` | `0x130` ⚠ |
| `AreaInstance.ServerDataPtr` | `0x5B0` | `0x5B8` | `0x5C8` |
| `AreaInstance.LocalPlayer` | `0x5D0` | `0x5D8` | `0x5E8` |
| `AreaInstance.AwakeEntities` | `0x6F0` | `0x718` | `0x750` |
| `AreaInstance.SleepingEntities` | `0x700` | `0x728` | `0x760` |
| `AreaInstance.TerrainMetadata` | `0x8D0` | `0x8F8` | `0x940` |
| `AtlasPanel.UiRootChildIndex` | 22 | 21 | `23` (22 filhos; só `--atlas-gates`, resto do Atlas não revalidado) |
| `AtlasNode.GridPos` | `0x310` | `0x320` | ? |
| `AtlasNode.DataStatus` | `0x2BC` | `0x2CF` | ? |

Sem mudança em 2026-12 (1.0): `InGameState.AreaInstanceData` (`0x2A0`), layout de `UiElement` /
`MapUiElement` (DefaultShift `+0x358`, Zoom `+0x390`), `Life` vitals, Entity Details/ComponentList.

⚠ Em 1.0 o `--recover` antigo pegava falso positivo (LocalPlayer no header sem AreaInfo ASCII) —
agora ranqueia hits e exige código de área ASCII.

Acrescente uma coluna a cada patch e registre o motivo no comentário do offset em `Poe2Offsets.cs`.

## Ao terminar

1. Atualize `Poe2Offsets.cs` (use ✓ só para o que foi confirmado ao vivo, ⚠ para o resto), os fatos em
   `CLAUDE.md` e a tabela acima.
2. Suba `<Version>` em `src/POE2Radar.Overlay/POE2Radar.Overlay.csproj`. **O usuário quer versão nova a cada
   alteração**, para saber qual build está usando.
3. Gere o `.exe` em `publish/vX.Y.Z/`, com as mesmas opções do `publish.ps1`, e copie a pasta `config` do
   usuário para lá.
4. Faça commit e envio **somente quando o usuário pedir**. Todo commit leva o `.exe` da mesma versão em
   `releases/POE2Radar-vX.Y.Z-win-x64.exe`, adicionado com `git add -f`, porque a pasta está no `.gitignore`.
5. O repositório é privado: `guilazarini/POE2Radar`. Nunca crie tag `v*` sem pedido, porque ela dispara a release.
6. Ao relatar, separe o que foi confirmado por sonda, o que foi confirmado pelo usuário no jogo e o que não foi testado.
