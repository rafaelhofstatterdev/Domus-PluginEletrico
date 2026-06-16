# DmEletrico — Plano dos próximos 10 itens (Roteamento + UI/UX)

Foco nos dois problemas levantados: **conduítes ruins** (não pegam o menor
caminho, não conectam, criam conexões inválidas ou "pegam a conexão de outro
lugar") e **UI/UX**. Cada item cita a causa-raiz no código atual.

Arquivos centrais:
- `src/DmEletrico/Core/Routing/ConduitBuilderService.cs`
- `src/DmEletrico/Core/Routing/OrthogonalRouter.cs`
- `src/DmEletrico/Core/Routing/RouteFitService.cs`
- `src/DmEletrico/UI/Routing/*`

> **Progresso:** BLOCO A (roteamento) — itens 1–6 ✅ e BLOCO B (UI/UX) — itens 7–10 ✅
> implementados (working tree). Ainda **não compilado/validado no Revit** por falta de
> .NET SDK no ambiente: rodar `dotnet build DmEletrico.sln -c Debug` na máquina com o SDK.
>
> Arquivos de UI do Bloco B: `UI/Themes/DmTheme.xaml` (tema), `UI/Routing/DmBuildResultWindow.*`
> (resultado clicável), `UI/Routing/DmProgressWindow.*` (progresso/cancelamento),
> `UI/Routing/DmConduitBuilder*` (seleção de circuitos + prévia) e o tema mesclado em
> todas as 9 janelas existentes.

---

## BLOCO A — Roteamento (itens 1–6)

### 1. Métrica da árvore = comprimento ROTEADO, não distância em linha reta
**Causa-raiz:** `ProcessCircuit` monta a árvore (Prim) minimizando
`pos[i].DistanceTo(pos[j])` — distância euclidiana. Mas o conduíte corre
ortogonal (Manhattan / sobe à espinha). A árvore "mínima" em linha reta **não é
mínima** no metal que de fato é instalado: dois pontos perto em linha reta podem
exigir um desvio grande até a espinha, enquanto voltar ao quadro seria mais
curto. É a causa nº 1 de "não está no menor caminho".
**O que fazer:** trocar o peso da aresta pelo comprimento do caminho realmente
gerado por `CaminhoComStubs`/`OrthogonalRouter` (Manhattan + stubs + espinha).
Calcular o custo de cada aresta candidata com a mesma função que constrói a
geometria, e só então rodar o Prim. Cachear os custos para não recomputar.

### 2. Escolher a melhor forma do "L" e a melhor espinha
**Causa-raiz:** `RouteParede`/`RouteTeto` usam um template fixo (sempre X→Y→Z, ou
sobe→X→Y→desce). Nunca comparam **X-primeiro vs Y-primeiro** nem otimizam a
elevação da espinha; pegam a primeira forma, que muitas vezes é a mais longa ou a
que cruza o ambiente.
**O que fazer:** gerar as duas ordens (XY e YX), e no modo teto também variar a
elevação da espinha entre as alturas plausíveis; escolher a de menor comprimento
(e, em empate, a com menos curvas). Manter tudo ortogonal. Expor isso para o item 1.

### 3. Garantir conexão por construção (acabar com "não conecta")
**Causa-raiz dupla:**
  (a) `TentarConectar` só liga quando os conectores coincidem ≤3 mm **e** estão
  anti-paralelos (`dot ≤ -0,7`); quando a geometria não bate exatamente, ele
  **silenciosamente não conecta** — o conduíte fica encostado e solto.
  (b) `CaminhoComStubs` **abandona o stub** quando detecta reversão (`Reverte`),
  fazendo o conduíte sair do conector numa direção que **não** é o eixo do
  conector → quebra o anti-paralelismo → `TentarConectar` falha.
**O que fazer:** garantir SEMPRE um pequeno segmento final colinear ao
`AxisOut(conector)` em cada ponta (nunca abandonar totalmente o stub; se houver
reversão, resolver com curva/ajuste de espinha, não removendo o alinhamento).
Assim o conector do conduíte nasce exatamente anti-paralelo e a conexão é
sempre válida. Tornar a tolerância e o limiar de dot constantes nomeadas.

### 4. Atribuição GLOBAL de conectores por nó (fim do "pega a conexão de outro lugar")
**Causa-raiz:** `EscolherConectorConduite` é chamado por aresta, isoladamente.
Num nó-junção (ex.: luminária com 2+ saídas), cada aresta pega "o melhor
conector livre no momento", na ordem em que o Prim emitiu as arestas — uma
aresta distante pode abocanhar o conector que geometricamente pertencia à aresta
vizinha, e o conduíte parece "vir do lado errado".
**O que fazer:** depois de fechar a topologia, para cada nó com várias arestas,
resolver a **atribuição conector↔aresta** de uma vez (casamento guloso/Hungarian
por melhor alinhamento angular aresta×eixo-do-conector), e só então rotear. Cada
saída usa o conector que aponta para ela.

### 5. Endurecer a identificação de conector na junção (conexões inválidas/cruzadas)
**Causa-raiz:** `FindConnectorAt` pega o conector **mais próximo** dentro de
1 cm. Em junções onde várias pontas coincidem (cotovelos, tês), o "mais próximo"
pode ser o conector de OUTRO conduíte → cotovelo/conexão criada no lugar errado
("conexão inválida"). `CriarCurvas` e `ConectarPontas` dependem disso.
**O que fazer:** apertar a tolerância e desempatar por **alinhamento de eixo**
(o conector cujo BasisZ encara o segmento), não só por distância; pular junção
ambígua emitindo aviso rastreável em vez de criar conexão errada. Validar que os
dois conectores do `NewElbowFitting` pertencem aos conduítes esperados.

### 6. Passe de validação + auto-reparo + destaque do que falhou
**Causa-raiz:** hoje o resultado é um contador (`Conexoes`, `CurvasCriadas`); o
usuário não sabe **qual** dispositivo ficou solto nem **onde**. `RouteFitService`
limpa degenerados/órfãos, mas não fecha conexões soltas.
**O que fazer:** após construir, varrer conectores de conduíte ainda livres que
deveriam estar ligados, tentar reparo (encurtar/estender a ponta ao conector,
recriar curva) e, no que sobrar, registrar `ElementId` para a UI **dar zoom e
destacar** (item 9). Integrar esse passe ao Route Fit também.

---

## BLOCO B — UI/UX (itens 7–10)

### 7. Tema e biblioteca de estilos compartilhada (consistência visual)
**Causa-raiz:** cada janela WPF (`DmConduitBuilderWindow`, `DmCircuitLoadWindow`,
`DmDocCenterWindow`, …) tem estilo solto e inline, largura fixa `420`,
`ResizeMode="NoResize"`. Sem identidade, apertado, não acompanha o Revit.
**O que fazer:** criar um `Themes/DmEletrico.xaml` (ResourceDictionary) com
paleta, tipografia, estilos de `Button/ComboBox/GroupBox/TextBlock`, espaçamentos
e um `Window` base; aplicar em todas as janelas via `MergedDictionaries`.
Janelas redimensionáveis com largura mínima sensata.

### 8. Resultado rico em vez de TaskDialog de texto cru
**Causa-raiz:** o relatório é `report.ToString()` num TaskDialog — parede de
texto, sem ação. Avisos truncados em 20.
**O que fazer:** janela de resultado com resumo (criados/curvas/conexões/
compartilhados), lista de avisos **clicáveis** (clicar → zoom no elemento) e
separação visível entre sucesso, aviso e falha. Reusa o tema do item 7 e o
rastreamento de falhas do item 6.

### 9. Pré-visualização e seleção antes de aplicar
**Causa-raiz:** o builder cria tudo direto na transação; o usuário só descobre o
resultado depois de criado e precisa desfazer um modelo inteiro. O diálogo só tem
o combo "Modo".
**O que fazer:** modo **prévia** — desenhar o caminho proposto (DirectShape/linhas
temporárias ou destaque) e mostrar nº de trechos/curvas/comprimento antes de
confirmar; permitir escolher **quais circuitos/QDCs** entram (lista com
checkboxes), não só "todos". Botão "Aplicar" efetiva a transação.

### 10. Progresso, cancelamento e feedback em modelos grandes
**Causa-raiz:** `BuildForCircuits` roda em laço síncrono sem feedback; em modelo
grande a janela "congela" e não há como cancelar.
**O que fazer:** barra de progresso por circuito, botão **Cancelar** cooperativo
(checa um token entre circuitos e faz rollback limpo) e contagem ao vivo.
Mensagens claras quando faltam pré-requisitos (sem `ConduitType`, sem conectores
de conduíte na família).

---

### Como vou medir "melhorou"
- **Menor caminho:** comprimento total de metal por circuito cai vs. baseline
  atual (item 1+2).
- **Conecta:** % de pontas que fecham conexão sobe para ~100% num modelo-teste
  (item 3+4+5); zero conectores soltos inesperados no passe de validação (item 6).
- **Sem conexão errada:** zero curvas/conexões criadas entre conduítes de arestas
  diferentes (item 5).
- **UX:** todas as janelas no mesmo tema, resultado clicável, prévia antes de
  aplicar (itens 7–10).
