using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Electrical;
using DmEletrico.Core.Calculation;
using DmEletrico.Core.Circuits;

namespace DmEletrico.Core.Routing
{
    /// <summary>Resumo da execução do Conduit Builder, exibido ao usuário.</summary>
    public sealed class ConduitBuildReport
    {
        public int CircuitosProcessados { get; set; }
        public int ConduitesCriados { get; set; }
        public int CurvasCriadas { get; set; }
        public int Conexoes { get; set; }
        public int ConexoesFalhas { get; set; }
        public int TrechosCompartilhados { get; set; }
        public List<string> Avisos { get; } = new();

        /// <summary>Elementos cujo conduíte ficou encostado mas sem ligação — para a UI dar zoom/destaque.</summary>
        public List<ElementId> ElementosNaoConectados { get; } = new();

        public override string ToString()
        {
            var sb = new System.Text.StringBuilder();
            sb.AppendLine($"Circuitos processados: {CircuitosProcessados}");
            sb.AppendLine($"Conduítes criados: {ConduitesCriados}");
            sb.AppendLine($"Curvas (fittings) criadas: {CurvasCriadas}");
            sb.AppendLine($"Conexões a dispositivos/painel: {Conexoes}");
            if (ConexoesFalhas > 0)
                sb.AppendLine($"Conexões NÃO fechadas: {ConexoesFalhas}");
            sb.AppendLine($"Trechos compartilhados (multi-circuito): {TrechosCompartilhados}");
            if (Avisos.Count > 0)
            {
                sb.AppendLine("\nAvisos:");
                foreach (var a in Avisos.Take(20)) sb.AppendLine("• " + a);
                if (Avisos.Count > 20) sb.AppendLine($"… e mais {Avisos.Count - 20}.");
            }
            return sb.ToString();
        }
    }

    /// <summary>Resumo de uma PRÉVIA (dry-run) do roteamento, sem criar nada (item 9).</summary>
    public sealed class ConduitPlano
    {
        public int Circuitos { get; set; }
        public int Trechos { get; set; }
        public int Curvas { get; set; }
        public double ComprimentoM { get; set; }

        public override string ToString()
            => $"Circuitos: {Circuitos}   •   Trechos: {Trechos}   •   Curvas: {Curvas}   •   Comprimento: {ComprimentoM:F1} m";
    }

    /// <summary>
    /// Conduit Builder (requisito 3). Roteia conduítes mirando e conectando os
    /// conectores de CONDUÍTE (DomainCableTrayConduit) dos dispositivos e do QDC —
    /// padrão das famílias OFElétrico. Trabalha sobre circuitos lógicos (Dm_Quadro
    /// + Dm_NumeroCircuito) ou, no modo "dispositivos selecionados", conecta apenas
    /// os dispositivos escolhidos. Deve ser chamado dentro de uma transação aberta.
    /// </summary>
    public sealed class ConduitBuilderService
    {
        private const double Tol = 1e-6;
        private readonly ElectricalCalculator _calc = new();

        private sealed class ConduitMeta
        {
            public Conduit Conduit = null!;
            public string SegKey = "";
            public string CircuitoId = "";
            public string CircuitoNumero = "";
            public int NumCondutores;
            public double Secao;
            public double Corrente;
            public double Fct;
        }

        // ===== Entradas =====

        public ConduitBuildReport Build(Document doc, DmProjectSettings settings, ConduitBuildOptions options)
        {
            if (options.Modo == ModoSelecao.DispositivosSelecionados)
                return BuildBetweenDevices(doc, settings, options);

            var circuitos = LogicalCircuits.All(doc).Where(c => c.Painel != null).ToList();
            return BuildForCircuits(doc, settings, circuitos, options);
        }

        /// <param name="onProgresso">Callback (feitos, total) chamado por circuito (item 10).</param>
        /// <param name="cancelado">Consultado antes de cada circuito; true interrompe (item 10).</param>
        public ConduitBuildReport BuildForCircuits(
            Document doc, DmProjectSettings settings, IEnumerable<LogicalCircuit> circuitos,
            ConduitBuildOptions? options = null, Action<int, int>? onProgresso = null, Func<bool>? cancelado = null)
        {
            var report = new ConduitBuildReport();
            options ??= ConduitBuildOptions.Default(doc);
            var tetoId = options.ResolveTetoPiso(doc);
            var paredeId = options.ResolveParede(doc);
            if (tetoId == ElementId.InvalidElementId)
            {
                report.Avisos.Add("Nenhum tipo de conduíte (ConduitType) carregado no projeto.");
                return report;
            }

            var lista = circuitos.ToList();
            int total = lista.Count, feitos = 0;
            onProgresso?.Invoke(0, total);

            var metas = new List<ConduitMeta>();
            foreach (var c in lista)
            {
                if (cancelado != null && cancelado())
                {
                    report.Avisos.Add("Operação cancelada — os circuitos restantes não foram roteados.");
                    break;
                }
                try { ProcessCircuit(doc, settings, c, tetoId, paredeId, options, report, metas); }
                catch (Exception ex) { report.Avisos.Add($"Circuito {c.Quadro}/{c.Numero}: {ex.Message}"); }
                onProgresso?.Invoke(++feitos, total);
            }
            AgregarTrechosCompartilhados(metas, report);
            RepararEValidar(doc, metas.Select(m => m.Conduit), report);
            return report;
        }

        /// <summary>
        /// PRÉVIA (dry-run) — calcula a rota dos circuitos sem criar nada no modelo
        /// (item 9). Usa a mesma árvore mínima e os mesmos caminhos da construção, então
        /// o número de trechos/curvas e o comprimento batem com o que seria criado.
        /// Não deve abrir transação: é puramente leitura.
        /// </summary>
        public ConduitPlano Planejar(
            Document doc, DmProjectSettings settings, IEnumerable<LogicalCircuit> circuitos, ConduitBuildOptions? options = null)
        {
            options ??= ConduitBuildOptions.Default(doc);
            var plano = new ConduitPlano();

            foreach (var circuito in circuitos)
            {
                if (circuito.Painel == null || circuito.Dispositivos.Count == 0) continue;
                plano.Circuitos++;

                var nodes = new List<Element> { circuito.Painel };
                nodes.AddRange(circuito.Dispositivos);
                var custo = MatrizCustos(nodes, options, settings);

                var naArvore = new bool[nodes.Count];
                naArvore[0] = true;
                for (int restantes = nodes.Count - 1; restantes > 0; restantes--)
                {
                    int de = -1, para = -1; double melhor = double.MaxValue;
                    for (int i = 0; i < nodes.Count; i++)
                    {
                        if (!naArvore[i]) continue;
                        for (int j = 0; j < nodes.Count; j++)
                            if (!naArvore[j] && custo[i, j] < melhor) { melhor = custo[i, j]; de = i; para = j; }
                    }
                    if (para < 0) break;
                    naArvore[para] = true;

                    var caminho = CaminhoEntre(nodes[de], nodes[para], options, settings);
                    plano.Trechos += Math.Max(0, caminho.Count - 1);
                    plano.Curvas += Math.Max(0, caminho.Count - 2);
                    plano.ComprimentoM += UnitUtils.ConvertFromInternalUnits(
                        OrthogonalRouter.Comprimento(caminho), UnitTypeId.Meters);
                }
            }
            return plano;
        }

        private void ProcessCircuit(
            Document doc, DmProjectSettings settings, LogicalCircuit circuito,
            ElementId tetoId, ElementId paredeId, ConduitBuildOptions options,
            ConduitBuildReport report, List<ConduitMeta> metas)
        {
            var panel = circuito.Painel!;
            var dispositivos = circuito.Dispositivos;
            if (dispositivos.Count == 0) return;

            report.CircuitosProcessados++;

            var potenciaVa = dispositivos.Sum(d => ReadDouble(d, DmParameters.Potencia));
            var poles = Math.Max(1, (int)ReadDouble(dispositivos[0], DmParameters.NumeroPolos, 1));
            var nCondutores = poles + 2;
            var chave = circuito.Quadro + "|" + circuito.Numero;

            var levelId = ResolveLevelId(doc, panel);

            var correnteCirc = settings.TensaoNominal > 0 ? potenciaVa / settings.TensaoNominal : 0;
            var disjuntor = Nbr5410Tables.DisjuntorComercial(correnteCirc);
            foreach (var d in dispositivos) d.LookupParameter(DmParameters.Disjuntor)?.Set(disjuntor);

            // Topologia "vizinho mais próximo": árvore mínima (Prim) enraizada no
            // quadro. A cada passo liga o nó FORA da árvore mais próximo de algum nó
            // JÁ na árvore. Assim uma luminária-junção encadeia para a vizinha mais
            // próxima (usando um conector lateral livre por aresta) em vez de cada
            // dispositivo voltar isolado ao quadro.
            var nodes = new List<Element> { panel };
            nodes.AddRange(dispositivos);

            // Peso de cada aresta = comprimento REALMENTE roteado (ortogonal + stubs +
            // espinha), e não a distância em linha reta. Com o peso euclidiano a árvore
            // mínima era "mínima" no espaço errado e o conduíte não seguia o menor
            // percurso instalado; aqui ela enxerga o metal que de fato seria criado.
            var custo = MatrizCustos(nodes, options, settings);

            var naArvore = new bool[nodes.Count];
            naArvore[0] = true;

            // 1ª passada: monta a árvore (Prim) coletando as arestas, sem rotear ainda.
            var arestas = new List<(int de, int para)>();
            for (int restantes = nodes.Count - 1; restantes > 0; restantes--)
            {
                int de = -1, para = -1;
                double melhor = double.MaxValue;
                for (int i = 0; i < nodes.Count; i++)
                {
                    if (!naArvore[i]) continue;
                    for (int j = 0; j < nodes.Count; j++)
                    {
                        if (naArvore[j]) continue;
                        var d = custo[i, j];
                        if (d < melhor) { melhor = d; de = i; para = j; }
                    }
                }
                if (para < 0) break;
                naArvore[para] = true;
                arestas.Add((de, para));
            }

            // Atribuição GLOBAL de conectores por nó (item 4): cada nó-junção distribui
            // suas arestas pelos conectores que melhor as encaram, de uma vez. Sem isto,
            // uma aresta distante roubava o conector que apontava para a vizinha (o
            // conduíte parecia "vir do lado errado").
            var viaTeto = options.Caminho == CaminhoConduite.Teto;
            var (connA, connB) = AtribuirConectores(nodes, arestas, viaTeto);

            // 2ª passada: cria a geometria usando o conector já reservado para cada ponta.
            for (int k = 0; k < arestas.Count; k++)
            {
                var (de, para) = arestas[k];
                RotearAresta(doc, nodes[de], nodes[para], connA[k], connB[k], tetoId, paredeId, levelId,
                    potenciaVa, nCondutores, poles, chave, circuito.Numero, options, settings, report, metas);
            }
        }

        /// <summary>
        /// Matriz simétrica de custos das arestas (item 1). O custo é o comprimento do
        /// caminho ortogonal que <see cref="RotearAresta"/> de fato criaria — calculado
        /// uma única vez, antes de rotear, com todos os conectores ainda livres. É esse
        /// custo (não a distância em linha reta) que faz a árvore mínima escolher o
        /// menor percurso real.
        /// </summary>
        private double[,] MatrizCustos(IReadOnlyList<Element> nodes, ConduitBuildOptions options, DmProjectSettings settings)
        {
            int n = nodes.Count;
            var custo = new double[n, n];
            for (int i = 0; i < n; i++)
                for (int j = i + 1; j < n; j++)
                {
                    double c;
                    try { c = OrthogonalRouter.Comprimento(CaminhoEntre(nodes[i], nodes[j], options, settings)); }
                    catch { c = Origem(nodes[i]).DistanceTo(Origem(nodes[j])); } // fallback: linha reta
                    custo[i, j] = c;
                    custo[j, i] = c;
                }
            return custo;
        }

        /// <summary>
        /// Monta o caminho ortogonal entre dois nós escolhendo os conectores de cada
        /// ponta — exatamente o que <see cref="RotearAresta"/> faz para criar a
        /// geometria. Compartilhado com a matriz de custos para que estimativa e
        /// criação sigam a mesma rota.
        /// </summary>
        private IList<XYZ> CaminhoEntre(Element a, Element b, ConduitBuildOptions options, DmProjectSettings settings)
        {
            var locA = Origem(a);
            var locB = Origem(b);
            var viaTeto = options.Caminho == CaminhoConduite.Teto;
            var conA = EscolherConectorConduite(a, locB, viaTeto);
            var conB = EscolherConectorConduite(b, locA, viaTeto);
            var ptA = conA?.Origin ?? locA;
            var ptB = conB?.Origin ?? locB;
            var spineZ = SpineElevation(conA, ptA, conB, ptB);
            return CaminhoComStubs(conA, ptA, conB, ptB, spineZ, options.Caminho, settings);
        }

        /// <summary>
        /// Roteia e cria os conduítes de UMA aresta da árvore (quadro→dispositivo ou
        /// dispositivo→dispositivo): monta o caminho ortogonal, cria conduítes/curvas,
        /// conecta as pontas e aplica os parâmetros elétricos. Os conectores das duas
        /// pontas (<paramref name="conA"/>/<paramref name="conB"/>) já vêm reservados
        /// pela atribuição global do nó (item 4).
        /// </summary>
        private void RotearAresta(
            Document doc, Element elemA, Element elemB, Connector? conA, Connector? conB,
            ElementId tetoId, ElementId paredeId, ElementId levelId,
            double potenciaVa, int nCondutores, int poles, string chave, string circuitoNumero,
            ConduitBuildOptions options, DmProjectSettings settings,
            ConduitBuildReport report, List<ConduitMeta> metas)
        {
            var locA = Origem(elemA);
            var locB = Origem(elemB);

            var ptA = conA?.Origin ?? locA;
            var ptB = conB?.Origin ?? locB;

            var spineZ = SpineElevation(conA, ptA, conB, ptB);

            var caminho = CaminhoComStubs(conA, ptA, conB, ptB, spineZ, options.Caminho, settings);
            var trechoLenM = UnitUtils.ConvertFromInternalUnits(OrthogonalRouter.Comprimento(caminho), UnitTypeId.Meters);

            var r = _calc.Calcular(new TrechoInput
            {
                ComprimentoM = trechoLenM,
                PotenciaAparenteVa = potenciaVa,
                TensaoNominalV = settings.TensaoNominal,
                TemperaturaAmbienteC = settings.TemperaturaAmbiente,
                CircuitosAgrupados = 1
            });

            // Prioridade do diâmetro físico: forçado pelo usuário > tamanho do
            // conector do dispositivo (obrigatório para a conexão encaixar) > NBR.
            var diamConectorFeet = DiametroConectorFeet(conA, conB);
            var diametroMm = options.DiametroForcadoMm > 0
                ? options.DiametroForcadoMm
                : diamConectorFeet > 0
                    ? UnitUtils.ConvertFromInternalUnits(diamConectorFeet, UnitTypeId.Millimeters)
                    : ConduitSizing.DiametroNominal(r.SecaoAdotadaMm2, nCondutores);
            var diamFisicoFeet = UnitUtils.ConvertToInternalUnits(diametroMm, UnitTypeId.Millimeters);

            var conduits = CriarConduites(doc, tetoId, paredeId, levelId, caminho, report, diamFisicoFeet);
            CriarCurvas(doc, conduits, report);
            ConectarPontas(conduits, conA, conB, report);
            AplicarParametros(conduits, r, potenciaVa, diametroMm, nCondutores, poles,
                chave, elemB.Id.ToString(), circuitoNumero);

            // Pontas da aresta física (para a análise de topologia da fiação).
            foreach (var c in conduits)
            {
                SetString(c, DmParameters.NoA, elemA.Id.ToString());
                SetString(c, DmParameters.NoB, elemB.Id.ToString());
            }

            foreach (var c in conduits)
                metas.Add(new ConduitMeta
                {
                    Conduit = c, SegKey = SegKey(c), CircuitoId = chave, CircuitoNumero = circuitoNumero,
                    NumCondutores = nCondutores, Secao = r.SecaoAdotadaMm2, Corrente = r.CorrenteProjetoA, Fct = r.Fct
                });
        }

        /// <summary>Modo "dispositivos selecionados": conecta os dispositivos escolhidos.</summary>
        public ConduitBuildReport BuildBetweenDevices(Document doc, DmProjectSettings settings, ConduitBuildOptions options)
        {
            var report = new ConduitBuildReport();
            var tetoId = options.ResolveTetoPiso(doc);
            var paredeId = options.ResolveParede(doc);
            if (tetoId == ElementId.InvalidElementId)
            {
                report.Avisos.Add("Nenhum tipo de conduíte carregado no projeto.");
                return report;
            }

            var elems = options.Dispositivos.Select(id => doc.GetElement(id)).Where(e => e != null).Cast<Element>().ToList();
            if (elems.Count < 2)
            {
                report.Avisos.Add("Selecione ao menos dois dispositivos.");
                return report;
            }

            var levelId = ResolveLevelId(doc, elems[0]);
            var criados = new List<Conduit>();

            for (int i = 0; i < elems.Count - 1; i++)
            {
                var a = elems[i]; var b = elems[i + 1];
                var locA = Origem(a); var locB = Origem(b);

                var viaTeto = options.Caminho == CaminhoConduite.Teto;
                var conA = EscolherConectorConduite(a, locB, viaTeto);
                var conB = EscolherConectorConduite(b, locA, viaTeto);
                var ptA = conA?.Origin ?? locA;
                var ptB = conB?.Origin ?? locB;

                var spineZ = SpineElevation(conA, ptA, conB, ptB);

                report.Avisos.Add($"Trecho {i + 1}: conector A {DescreverEixo(conA)} | conector B {DescreverEixo(conB)}");

                var caminho = CaminhoComStubs(conA, ptA, conB, ptB, spineZ, options.Caminho, settings);

                var diamConectorFeet = DiametroConectorFeet(conA, conB);
                var diamMm = options.DiametroForcadoMm > 0
                    ? options.DiametroForcadoMm
                    : diamConectorFeet > 0
                        ? UnitUtils.ConvertFromInternalUnits(diamConectorFeet, UnitTypeId.Millimeters)
                        : 25;
                var diamFeet = UnitUtils.ConvertToInternalUnits(diamMm, UnitTypeId.Millimeters);

                var conduits = CriarConduites(doc, tetoId, paredeId, levelId, caminho, report, diamFeet);
                CriarCurvas(doc, conduits, report);
                ConectarPontas(conduits, conA, conB, report);
                criados.AddRange(conduits);

                foreach (var c in conduits)
                {
                    SetDouble(c, DmParameters.DiametroNominal, diamFeet);
                    SetString(c, DmParameters.NoA, a.Id.ToString());
                    SetString(c, DmParameters.NoB, b.Id.ToString());
                }
            }

            RepararEValidar(doc, criados, report);
            return report;
        }

        // ===== Pós-passe multi-circuito =====

        private void AgregarTrechosCompartilhados(List<ConduitMeta> metas, ConduitBuildReport report)
        {
            foreach (var grupo in metas.GroupBy(m => m.SegKey))
            {
                var circuitos = grupo.Select(m => m.CircuitoId).Distinct().ToList();
                if (circuitos.Count <= 1) continue;

                report.TrechosCompartilhados++;
                var fca = Nbr5410Tables.Fca(circuitos.Count);
                var totalCondutores = grupo.Select(m => new { m.CircuitoId, m.NumCondutores })
                    .GroupBy(x => x.CircuitoId).Sum(g => g.First().NumCondutores);
                var numeros = string.Join(", ", grupo.Select(m => m.CircuitoNumero).Distinct());

                var secaoGovernante = 0.0;
                foreach (var m in grupo)
                {
                    var secao = m.Fct * fca > 0 ? Nbr5410Tables.SecaoPorCapacidade(m.Corrente / (m.Fct * fca)) : m.Secao;
                    secaoGovernante = Math.Max(secaoGovernante, secao);
                    m.Secao = secao;
                }

                var diamFeet = UnitUtils.ConvertToInternalUnits(ConduitSizing.DiametroNominal(secaoGovernante, totalCondutores), UnitTypeId.Millimeters);
                foreach (var m in grupo)
                {
                    SetDouble(m.Conduit, DmParameters.Fca, fca);
                    SetDouble(m.Conduit, DmParameters.SecaoAdotada, m.Secao);
                    SetDouble(m.Conduit, DmParameters.BitolaFase, m.Secao);
                    SetDouble(m.Conduit, DmParameters.BitolaTerra, m.Secao);
                    SetDouble(m.Conduit, DmParameters.DiametroNominal, diamFeet);
                    SetInt(m.Conduit, DmParameters.NumCondutores, totalCondutores);
                    SetString(m.Conduit, DmParameters.CircuitosNoTrecho, numeros);
                }
            }
        }

        // ===== Passe final: reparo + validação (item 6) =====

        /// <summary>
        /// Passe final (item 6) executado depois de criar toda a malha. Em três etapas:
        ///   1) RELIGA pontas de conduíte coincidentes com um conector de conduíte livre
        ///      de dispositivo/painel (recupera ligações que a construção não fechou,
        ///      ex.: ponta que caiu sobre um conector diferente do mirado);
        ///   2) UNE pontas de conduítes vizinhos que se encostam mas não fecharam (junção
        ///      colinear que o cotovelo não cobriu);
        ///   3) VALIDA: o que sobrar encostado num conector de dispositivo é a contagem
        ///      autoritativa de falhas e vai para <see cref="ConduitBuildReport.ElementosNaoConectados"/>,
        ///      que a UI usa para selecionar/enquadrar exatamente onde ficou solto.
        /// </summary>
        private void RepararEValidar(Document doc, IEnumerable<Conduit> criados, ConduitBuildReport report)
        {
            var conduits = criados.Where(c => c != null && c.IsValidObject).Distinct().ToList();
            if (conduits.Count == 0) return;

            var alvos = ConectoresConduiteDispositivos(doc);

            // 1) Reparo conduíte → dispositivo.
            foreach (var conduit in conduits)
            {
                var man = conduit.ConnectorManager;
                if (man == null) continue;
                foreach (Connector cc in man.Connectors)
                {
                    if (cc.IsConnected) continue;
                    var alvo = AlvoCoincidente(alvos, cc.Origin);
                    if (alvo != null && ConectarSeValido(cc, alvo)) report.Conexoes++;
                }
            }

            // 2) Reparo conduíte → conduíte (junções coladas que o cotovelo não fechou).
            var pontas = new List<Connector>();
            foreach (var conduit in conduits)
            {
                var man = conduit.ConnectorManager;
                if (man == null) continue;
                foreach (Connector cc in man.Connectors)
                    if (!cc.IsConnected) pontas.Add(cc);
            }
            for (int i = 0; i < pontas.Count; i++)
                for (int j = i + 1; j < pontas.Count; j++)
                {
                    var a = pontas[i]; var b = pontas[j];
                    if (a.IsConnected || b.IsConnected) continue;
                    if (a.Origin.DistanceTo(b.Origin) > CoincTolFeet) continue;
                    try { a.ConnectTo(b); } catch { /* não colinear: precisaria de fitting */ }
                }

            // 3) Validação autoritativa: pontas ainda soltas sobre um conector de dispositivo.
            report.ElementosNaoConectados.Clear();
            int falhas = 0;
            foreach (var conduit in conduits)
            {
                var man = conduit.ConnectorManager;
                if (man == null) continue;
                foreach (Connector cc in man.Connectors)
                {
                    if (cc.IsConnected) continue;
                    var alvo = AlvoCoincidente(alvos, cc.Origin);
                    if (alvo == null) continue;
                    falhas++;
                    var ownerId = alvo.Owner?.Id;
                    if (ownerId != null && ownerId != ElementId.InvalidElementId)
                        report.ElementosNaoConectados.Add(ownerId);
                }
            }
            report.ConexoesFalhas = falhas;
            if (falhas > 0)
                report.Avisos.Add($"{falhas} ponta(s) ficaram encostadas num dispositivo sem fechar a ligação — destacadas na vista.");
        }

        /// <summary>Todos os conectores de conduíte das famílias (dispositivos/painéis) do documento.</summary>
        private static List<Connector> ConectoresConduiteDispositivos(Document doc)
        {
            var res = new List<Connector>();
            foreach (var fi in new FilteredElementCollector(doc).OfClass(typeof(FamilyInstance)).Cast<FamilyInstance>())
            {
                var man = fi.MEPModel?.ConnectorManager;
                if (man == null) continue;
                foreach (Connector c in man.Connectors)
                    if (c.Domain == Domain.DomainCableTrayConduit) res.Add(c);
            }
            return res;
        }

        private static Connector? AlvoCoincidente(List<Connector> alvos, XYZ pt)
        {
            foreach (var a in alvos)
                if (!a.IsConnected && a.Origin.DistanceTo(pt) <= CoincTolFeet) return a;
            return null;
        }

        // ===== Geometria =====

        private List<Conduit> CriarConduites(
            Document doc, ElementId tetoId, ElementId paredeId, ElementId levelId,
            IList<XYZ> caminho, ConduitBuildReport report, double diamFeet = 0)
        {
            var conduits = new List<Conduit>();
            for (int i = 0; i < caminho.Count - 1; i++)
            {
                var a = caminho[i]; var b = caminho[i + 1];
                if (a.DistanceTo(b) <= Tol) continue;
                var vertical = Math.Abs(b.Z - a.Z) > Math.Abs(b.X - a.X) + Math.Abs(b.Y - a.Y);
                var typeId = vertical && paredeId != ElementId.InvalidElementId ? paredeId : tetoId;
                var conduit = Conduit.Create(doc, typeId, a, b, levelId);

                // Diâmetro FÍSICO do conduíte (não só o parâmetro Dm_): sem isso o
                // conduíte fica no tamanho padrão do tipo, diferente do conector do
                // dispositivo, e a conexão/cotovelo falham.
                if (diamFeet > 0)
                {
                    try { conduit.get_Parameter(BuiltInParameter.RBS_CONDUIT_DIAMETER_PARAM)?.Set(diamFeet); }
                    catch { /* tamanho fora da lista de tamanhos do tipo */ }
                }

                conduits.Add(conduit);
                report.ConduitesCriados++;
            }
            return conduits;
        }

        private void CriarCurvas(Document doc, List<Conduit> conduits, ConduitBuildReport report)
        {
            for (int i = 0; i < conduits.Count - 1; i++)
            {
                var juncao = PontoComum(conduits[i], conduits[i + 1]);
                if (juncao == null) continue;
                var con1 = FindConnectorAt(conduits[i], juncao);
                var con2 = FindConnectorAt(conduits[i + 1], juncao);
                if (con1 == null || con2 == null) continue;

                // Não criar curva sobre um conector já ligado: seria "pegar" a conexão
                // de outra junção e produzir geometria inválida (item 5).
                if (con1.IsConnected || con2.IsConnected) continue;

                // Só vale curva quando há de fato uma mudança de direção. Conectores
                // colineares (mesma reta → dot ≈ -1) ou em dobra/sobreposição
                // (dot ≈ +1) não geram cotovelo válido; evita o fitting impossível.
                var d1 = con1.CoordinateSystem.BasisZ;
                var d2 = con2.CoordinateSystem.BasisZ;
                if (!d1.IsZeroLength() && !d2.IsZeroLength()
                    && System.Math.Abs(d1.Normalize().DotProduct(d2.Normalize())) > 0.99)
                    continue;

                try
                {
                    // NewElbowFitting respeita as Routing Preferences do ConduitType.
                    doc.Create.NewElbowFitting(con1, con2);
                    report.CurvasCriadas++;
                }
                catch { /* não suportado pelo tipo */ }
            }
        }

        private void ConectarPontas(List<Conduit> conduits, Connector? conInicio, Connector? conFim, ConduitBuildReport report)
        {
            if (conduits.Count == 0) return;
            RegistrarConexao(TentarConectar(conduits[0], conInicio), conInicio, report);
            RegistrarConexao(TentarConectar(conduits[conduits.Count - 1], conFim), conFim, report);
        }

        /// <summary>
        /// Conta as conexões fechadas durante a construção. A contagem de FALHAS e a
        /// lista de elementos soltos não são feitas aqui: ficam a cargo do passe final
        /// <see cref="RepararEValidar"/> (item 6), que é a autoridade depois do reparo —
        /// assim uma ponta religada no reparo não aparece como falha.
        /// </summary>
        private static void RegistrarConexao(bool ok, Connector? alvo, ConduitBuildReport report)
        {
            if (ok) report.Conexoes++;
        }

        /// <summary>
        /// Conecta SOMENTE quando a geometria é perfeita: conectores coincidentes
        /// (≤3 mm) e exatamente anti-paralelos (dot ≤ -0,95). Conexão "quase válida"
        /// é o que faz o Revit tentar mover o conduíte e falhar com "direção oposta /
        /// sem espaço" — aqui ela simplesmente não é tentada (a geometria fica
        /// encostada no conector, sem erro).
        /// </summary>
        private static bool TentarConectar(Conduit conduit, Connector? alvo)
        {
            if (alvo == null || alvo.IsConnected) return false;
            var cc = FindConnectorAt(conduit, alvo.Origin);
            if (cc == null) return false;
            return ConectarSeValido(cc, alvo);
        }

        /// <summary>
        /// Conecta dois conectores SOMENTE quando a geometria é perfeita: coincidentes
        /// (≤3 mm) e anti-paralelos (dot ≤ −0,9). Conexão "quase válida" é o que faz o
        /// Revit tentar mover o conduíte e falhar ("direção oposta / sem espaço"); aqui
        /// ela simplesmente não é tentada (fica encostada, sem erro). Usado tanto na
        /// construção quanto no passe de reparo (item 6).
        /// </summary>
        private static readonly double CoincTolFeet = UnitUtils.ConvertToInternalUnits(0.003, UnitTypeId.Meters);

        private static bool ConectarSeValido(Connector cc, Connector alvo)
        {
            if (cc.IsConnected || alvo.IsConnected) return false;
            if (cc.Origin.DistanceTo(alvo.Origin) > CoincTolFeet) return false;

            // Anti-paralelismo: como o item 3 garante a ponta colinear ao eixo do
            // conector, uma ligação legítima tem dot ≈ −1; o limiar −0,9 rejeita as
            // "quase válidas" que o Revit distorce em conexão inválida (item 5).
            var da = alvo.CoordinateSystem.BasisZ;
            var dc = cc.CoordinateSystem.BasisZ;
            if (da.IsZeroLength() || dc.IsZeroLength()) return false;
            if (da.Normalize().DotProduct(dc.Normalize()) > -0.9) return false;

            try { cc.ConnectTo(alvo); return true; }
            catch { return false; }
        }

        private void AplicarParametros(List<Conduit> conduits, TrechoResultado r, double potenciaVa,
            double diametroMm, int nCondutores, int nFases, string circuitoId, string dispositivoId, string circuitoNumero)
        {
            var diamFeet = UnitUtils.ConvertToInternalUnits(diametroMm, UnitTypeId.Millimeters);
            foreach (var c in conduits)
            {
                SetDouble(c, DmParameters.PotenciaAparente, potenciaVa);
                SetDouble(c, DmParameters.CorrenteProjeto, r.CorrenteProjetoA);
                SetDouble(c, DmParameters.Fct, r.Fct);
                SetDouble(c, DmParameters.Fca, r.Fca);
                SetDouble(c, DmParameters.SecaoAdotada, r.SecaoAdotadaMm2);
                SetDouble(c, DmParameters.QuedaTensao, r.QuedaTensaoPercent);
                SetDouble(c, DmParameters.DiametroNominal, diamFeet);
                SetInt(c, DmParameters.NumCondutores, nCondutores);
                SetString(c, DmParameters.CircuitoOrigemId, circuitoId);
                SetString(c, DmParameters.DispositivoId, dispositivoId);
                SetString(c, DmParameters.CircuitosNoTrecho, circuitoNumero);
                SetInt(c, DmParameters.NumFases, nFases);
                SetInt(c, DmParameters.NumNeutros, 1);
                SetInt(c, DmParameters.NumTerras, 1);
                SetInt(c, DmParameters.NumRetornos, 0);
                SetDouble(c, DmParameters.BitolaFase, r.SecaoAdotadaMm2);
                SetDouble(c, DmParameters.BitolaTerra, r.SecaoAdotadaMm2);
            }
        }

        /// <summary>
        /// Monta o caminho com "stubs" alinhados ao eixo de cada conector: um trecho
        /// sai do conector na direção do seu eixo snapado para FORA do dispositivo
        /// (lateral, para cima ou para baixo — o que a família definir; nunca para
        /// dentro) antes de virar para o roteamento principal. Pontos colineares são
        /// fundidos para que stub + trecho virem um único conduíte (sem fitting
        /// impossível no meio).
        /// </summary>
        private static readonly double MergeTolFeet = UnitUtils.ConvertToInternalUnits(0.04, UnitTypeId.Meters); // ~4 cm

        /// <summary>
        /// Arranque a partir do conector. PRECISA ser maior que o raio de curvatura
        /// do cotovelo (~15 cm para conduíte de 25 mm); com stub menor o fitting não
        /// cabe e o Revit acusa "não há espaço para criar as conexões".
        /// </summary>
        private static readonly double StubFeet = UnitUtils.ConvertToInternalUnits(0.25, UnitTypeId.Meters); // 25 cm

        /// <summary>
        /// Elevação da espinha horizontal: o topo do stub mais alto entre as duas
        /// pontas. Assim a rota nunca sobe acima de quem já está no teto (uma
        /// luminária a 2,85 m corre ~na própria altura, não num plano global a 3,0 m)
        /// e nenhuma ponta precisa "mergulhar" abaixo do seu stub vertical.
        /// </summary>
        private static double SpineElevation(Connector? a, XYZ pa, Connector? b, XYZ pb)
            => Math.Max(StubTopZ(a, pa), StubTopZ(b, pb));

        private static double StubTopZ(Connector? c, XYZ p)
        {
            if (c == null) return p.Z;
            // Só conta o stub que SOBE: um conector lateral/inferior não eleva a espinha.
            return AxisOut(c).Z > 0.5 ? p.Z + StubFeet : p.Z;
        }

        private static IList<XYZ> CaminhoComStubs(Connector? conA, XYZ ptA, Connector? conB, XYZ ptB, double spineZ, CaminhoConduite caminho, DmProjectSettings settings)
        {
            // Arranque curto: só o necessário para sair da caixa e caber o cotovelo.
            var stub = StubFeet;

            var startMid = ptA;
            var endMid = ptB;
            if (conA != null) startMid = conA.Origin + AxisOut(conA) * stub;
            if (conB != null) endMid = conB.Origin + AxisOut(conB) * stub;

            // Pernas verticais menores que um fitting não cabem: se a espinha está
            // quase na altura de uma das pontas, alinha-a a essa ponta (sem micro-subida).
            var minLeg = UnitUtils.ConvertToInternalUnits(0.15, UnitTypeId.Meters);
            var dA = Math.Abs(spineZ - startMid.Z);
            var dB = Math.Abs(spineZ - endMid.Z);
            if (dA < minLeg && dB < minLeg) spineZ = Math.Max(startMid.Z, endMid.Z);
            else if (dA < minLeg) spineZ = startMid.Z;
            else if (dB < minLeg) spineZ = endMid.Z;

            // O stub axial NUNCA é abandonado. Ele garante que o conduíte nasce/termina
            // colinear ao eixo do conector e, portanto, ANTI-PARALELO a ele — condição
            // que o ConnectTo exige para fechar a conexão (item 3).
            //
            // Tenta as DUAS ordens do "L" (X-primeiro e Y-primeiro) e fica com a de menos
            // vértices (item 2): o comprimento Manhattan é o mesmo, mas a ordem decide se
            // o trecho CONTINUA o stub lateral do conector (funde e poupa uma curva) ou
            // vira logo de saída. Menos curvas = trecho mais limpo e menos fittings.
            var melhor = MontarComStubs(EscolherCaminho(startMid, endMid, spineZ, caminho, settings, true), conA, conB);
            var alt = MontarComStubs(EscolherCaminho(startMid, endMid, spineZ, caminho, settings, false), conA, conB);
            return alt.Count < melhor.Count ? alt : melhor;
        }

        /// <summary>
        /// Eixo EXATO do conector (BasisZ), normalizado. NÃO snapar: o ConnectTo
        /// exige que o conduíte fique anti-paralelo ao eixo real do conector; snapar
        /// um conector radial quebraria isso ("direção oposta") e um leve componente
        /// vertical viraria ±Z, inflando a espinha (loops). A seleção é que prioriza
        /// conectores já alinhados a um eixo (ver EscolherConectorConduite).
        /// </summary>
        private static XYZ AxisOut(Connector con)
        {
            var d = con.CoordinateSystem.BasisZ;
            return d.IsZeroLength() ? XYZ.BasisZ : d.Normalize();
        }

        /// <summary>Quão alinhado a um eixo (±X/±Y/±Z) está o vetor: 1 = axial, ~0,71 = 45°.</summary>
        private static double Axialidade(XYZ v)
            => Math.Max(Math.Abs(v.X), Math.Max(Math.Abs(v.Y), Math.Abs(v.Z)));

        /// <summary>Descrição curta do eixo do conector para diagnóstico no relatório.</summary>
        private static string DescreverEixo(Connector? c)
        {
            if (c == null) return "(nenhum livre)";
            var d = AxisOut(c);
            string dir = Math.Abs(d.Z) > 0.9 ? (d.Z > 0 ? "↑ cima" : "↓ baixo")
                       : Axialidade(d) >= 0.9 ? "lateral axial"
                       : "diagonal";
            return $"{dir} ({d.X:F2}, {d.Y:F2}, {d.Z:F2})";
        }

        /// <summary>
        /// Funde pontos consecutivos a menos de ~4 cm para o Revit não tentar criar
        /// segmentos menores que um fitting. O último ponto (alvo da conexão) é
        /// sempre preservado: se ficar perto do anterior, o anterior é descartado.
        /// </summary>
        private static IList<XYZ> Dedupe(IList<XYZ> pts)
        {
            var result = new List<XYZ>();
            for (int i = 0; i < pts.Count; i++)
            {
                var p = pts[i];
                var ultimo = i == pts.Count - 1;
                if (result.Count == 0) { result.Add(p); continue; }

                if (result[result.Count - 1].DistanceTo(p) > MergeTolFeet)
                    result.Add(p);
                else if (ultimo)
                    result[result.Count - 1] = p; // mantém o alvo exato
            }
            return result;
        }

        /// <summary>Remove vértices colineares: trechos na mesma direção viram um só conduíte.</summary>
        private static IList<XYZ> SimplificarColineares(IList<XYZ> pts)
        {
            if (pts.Count < 3) return pts;
            var result = new List<XYZ> { pts[0] };
            for (int i = 1; i < pts.Count - 1; i++)
            {
                var d1 = pts[i] - result[result.Count - 1];
                var d2 = pts[i + 1] - pts[i];
                if (d1.IsZeroLength() || d2.IsZeroLength()) continue;
                if (d1.Normalize().IsAlmostEqualTo(d2.Normalize(), 1e-6)) continue; // colinear
                result.Add(pts[i]);
            }
            result.Add(pts[pts.Count - 1]);
            return result;
        }

        private static IList<XYZ> EscolherCaminho(XYZ a, XYZ b, double spineZ, CaminhoConduite caminho, DmProjectSettings settings, bool xPrimeiro)
        {
            // Ambos/Direto → linha reta (qualquer ângulo, incl. 45°), igual ao OFElétrico.
            // Não há ordem de "L" a escolher; ignora xPrimeiro.
            if (settings.Modo == ModoRoteamento.Direto || caminho == CaminhoConduite.Ambos)
                return OrthogonalRouter.RouteDireto(a, b);
            // Teto → sobe à espinha, corre, desce; Parede → ortogonal no plano.
            return caminho == CaminhoConduite.Teto
                ? OrthogonalRouter.RouteTeto(a, b, spineZ, xPrimeiro)
                : OrthogonalRouter.RouteParede(a, b, xPrimeiro);
        }

        /// <summary>
        /// Acrescenta os stubs axiais (origem de cada conector) às pontas do caminho do
        /// meio e simplifica: funde pontos próximos e remove vértices colineares. É aqui
        /// que o stub se funde com o primeiro/último trecho quando a ordem do "L"
        /// continua o eixo do conector, poupando uma curva (item 2).
        /// </summary>
        private static IList<XYZ> MontarComStubs(IList<XYZ> middle, Connector? conA, Connector? conB)
        {
            var pts = new List<XYZ>();
            if (conA != null) pts.Add(conA.Origin);
            foreach (var p in middle) pts.Add(p);
            if (conB != null) pts.Add(conB.Origin);
            return SimplificarColineares(Dedupe(pts));
        }

        // ===== Conectores =====

        private static ConnectorManager? ConnectorManagerOf(Element e)
            => (e as FamilyInstance)?.MEPModel?.ConnectorManager ?? (e as MEPCurve)?.ConnectorManager;

        /// <summary>
        /// Escolhe o conector de conduíte livre alinhado com o PRIMEIRO movimento da
        /// rota, não com a reta até o alvo. Esse é o ponto-chave para pegar o conector
        /// SUPERIOR de uma tomada quando o conduíte vai subir ao teto: mesmo que o
        /// destino esteja longe na horizontal, a rota sai verticalmente, então o
        /// conector certo é o que aponta para a espinha — não o lateral.
        ///
        ///  - via teto  → o alvo de mira é o ponto na espinha logo acima do dispositivo
        ///                (primeiro movimento = subir);
        ///  - parede/direto → o alvo de mira é o outro dispositivo na mesma altura
        ///                (primeiro movimento = correr na horizontal).
        /// </summary>
        private static Connector? EscolherConectorConduite(Element e, XYZ outroPonto, bool viaTeto)
        {
            var manager = ConnectorManagerOf(e);
            if (manager == null) return null;

            var loc = Origem(e);

            // Direção desejada do conector:
            //  - via teto → para CIMA (entra/sai pelo topo; na parede fica vertical);
            //  - no plano → direto NA DIREÇÃO 3D do outro dispositivo (curto, como o
            //    OFElétrico): se o alvo está abaixo, pega o conector de baixo; ao lado,
            //    o lateral certo. Sem subir ao teto.
            var paraAlvo = outroPonto - loc;
            XYZ desejada = viaTeto
                ? XYZ.BasisZ
                : (paraAlvo.IsZeroLength() ? XYZ.BasisX : paraAlvo.Normalize());

            var centro = CentroDe(e);

            Connector? best = null;
            double bestScore = double.NegativeInfinity;
            Connector? fallback = null;

            foreach (Connector c in manager.Connectors)
            {
                if (c.IsConnected) continue;
                if (c.Domain != Domain.DomainCableTrayConduit) continue;
                fallback ??= c;

                var score = ScoreConector(c, desejada, centro);
                if (score > bestScore) { bestScore = score; best = c; }
            }
            return best ?? fallback;
        }

        /// <summary>
        /// Atribui, para cada nó, qual conector de conduíte vai para cada aresta
        /// incidente — resolvendo o nó inteiro de uma vez (item 4). Faz um casamento
        /// guloso por melhor alinhamento (aresta × eixo do conector), aproximando o
        /// emparelhamento de peso máximo, para que cada saída use o conector que de
        /// fato a encara. Roda antes de qualquer conexão, com todos os conectores livres.
        /// Retorna, por índice de aresta, o conector da ponta A (nó "de") e da ponta B.
        /// </summary>
        private (Connector?[] connA, Connector?[] connB) AtribuirConectores(
            IReadOnlyList<Element> nodes, IReadOnlyList<(int de, int para)> arestas, bool viaTeto)
        {
            var connA = new Connector?[arestas.Count];
            var connB = new Connector?[arestas.Count];

            for (int n = 0; n < nodes.Count; n++)
            {
                // Endpoints incidentes a este nó e a direção que cada um quer encarar.
                var eps = new List<(int k, bool ladoA, XYZ dir)>();
                var locN = Origem(nodes[n]);
                for (int k = 0; k < arestas.Count; k++)
                {
                    var (de, para) = arestas[k];
                    if (de == n) eps.Add((k, true, viaTeto ? XYZ.BasisZ : Dir(locN, Origem(nodes[para]))));
                    if (para == n) eps.Add((k, false, viaTeto ? XYZ.BasisZ : Dir(locN, Origem(nodes[de]))));
                }
                if (eps.Count == 0) continue;

                var livres = ConectoresConduiteLivres(nodes[n]);
                if (livres.Count == 0) continue;
                var centro = CentroDe(nodes[n]);

                // Candidatos (endpoint, conector, score), ordenados do melhor para o pior.
                var cand = new List<(int ei, int ci, double s)>();
                for (int ei = 0; ei < eps.Count; ei++)
                    for (int ci = 0; ci < livres.Count; ci++)
                    {
                        var s = ScoreConector(livres[ci], eps[ei].dir, centro);
                        if (!double.IsNegativeInfinity(s)) cand.Add((ei, ci, s));
                    }
                cand.Sort((x, y) => y.s.CompareTo(x.s));

                var epOk = new bool[eps.Count];
                var ciOk = new bool[livres.Count];
                foreach (var (ei, ci, _) in cand)
                {
                    if (epOk[ei] || ciOk[ci]) continue;
                    epOk[ei] = true; ciOk[ci] = true;
                    Atribui(eps[ei], livres[ci], connA, connB);
                }

                // Sobrando arestas (mais arestas que conectores): reusam o conector mais
                // alinhado — vira uma junção/tê, mas nenhuma aresta fica sem ponta.
                for (int ei = 0; ei < eps.Count; ei++)
                {
                    if (epOk[ei]) continue;
                    Connector? melhor = null; double best = double.NegativeInfinity;
                    foreach (var c in livres)
                    {
                        var s = ScoreConector(c, eps[ei].dir, centro);
                        if (s > best) { best = s; melhor = c; }
                    }
                    if (melhor != null) Atribui(eps[ei], melhor, connA, connB);
                }
            }
            return (connA, connB);
        }

        private static void Atribui((int k, bool ladoA, XYZ dir) ep, Connector c, Connector?[] connA, Connector?[] connB)
        {
            if (ep.ladoA) connA[ep.k] = c; else connB[ep.k] = c;
        }

        private static XYZ Dir(XYZ from, XYZ to)
        {
            var v = to - from;
            return v.IsZeroLength() ? XYZ.BasisX : v.Normalize();
        }

        /// <summary>
        /// Pontuação de um conector para encarar uma direção desejada (maior = melhor):
        /// alinhamento do eixo com a direção (domina) + axialidade. −∞ se o conector
        /// aponta para DENTRO do dispositivo. Fonte única usada pela escolha individual
        /// e pela atribuição global.
        /// </summary>
        private static double ScoreConector(Connector c, XYZ desejada, XYZ centro)
        {
            var eixo = AxisOut(c); // eixo EXATO apontando para fora
            var paraFora = c.Origin - centro;
            if (!paraFora.IsZeroLength() && eixo.DotProduct(paraFora.Normalize()) < -0.3)
                return double.NegativeInfinity;
            return eixo.DotProduct(desejada) * 10.0 + Axialidade(eixo) * 1.5;
        }

        private static List<Connector> ConectoresConduiteLivres(Element e)
        {
            var res = new List<Connector>();
            var man = ConnectorManagerOf(e);
            if (man == null) return res;
            foreach (Connector c in man.Connectors)
                if (!c.IsConnected && c.Domain == Domain.DomainCableTrayConduit)
                    res.Add(c);
            return res;
        }

        private static XYZ CentroDe(Element e)
        {
            var bb = e.get_BoundingBox(null);
            if (bb != null) return (bb.Min + bb.Max) * 0.5;
            return (e.Location as LocationPoint)?.Point ?? XYZ.Zero;
        }

        /// <summary>Maior diâmetro (pés) entre os conectores redondos das pontas; 0 se nenhum.</summary>
        private static double DiametroConectorFeet(Connector? a, Connector? b)
        {
            double d = 0;
            foreach (var c in new[] { a, b })
            {
                if (c == null) continue;
                try
                {
                    if (c.Shape == ConnectorProfileType.Round)
                        d = Math.Max(d, c.Radius * 2);
                }
                catch { /* conector sem perfil definido */ }
            }
            return d;
        }

        private static Connector? FindConnectorAt(MEPCurve conduit, XYZ pt)
        {
            var manager = conduit.ConnectorManager;
            if (manager == null) return null;
            Connector? best = null;
            double bestDist = double.MaxValue, segDist = double.MaxValue;
            foreach (Connector con in manager.Connectors)
            {
                var d = con.Origin.DistanceTo(pt);
                if (d < bestDist) { segDist = bestDist; bestDist = d; best = con; }
                else if (d < segDist) segDist = d;
            }
            if (bestDist > 1e-2) return null;
            // Ambíguo: dois conectores praticamente sobre o ponto (conduíte degenerado)
            // → não arrisca casar com o conector errado (item 5). O Route Fit remove
            // esses trechos de comprimento ~zero.
            if (segDist <= 1e-2) return null;
            return best;
        }

        private static XYZ Origem(Element e)
        {
            if ((e.Location as LocationPoint)?.Point is XYZ p) return p;
            var man = ConnectorManagerOf(e);
            if (man != null)
                foreach (Connector c in man.Connectors) return c.Origin;
            var bb = e.get_BoundingBox(null);
            return bb != null ? (bb.Min + bb.Max) * 0.5 : XYZ.Zero;
        }

        private static XYZ? PontoComum(Conduit a, Conduit b)
        {
            foreach (var pa in EndPoints(a))
                foreach (var pb in EndPoints(b))
                    if (pa.DistanceTo(pb) <= 1e-4) return pa;
            return null;
        }

        private static IEnumerable<XYZ> EndPoints(Conduit c)
        {
            var curve = (c.Location as LocationCurve)?.Curve;
            if (curve == null) yield break;
            yield return curve.GetEndPoint(0);
            yield return curve.GetEndPoint(1);
        }

        private static ElementId ResolveLevelId(Document doc, Element e)
        {
            if (e.LevelId != null && e.LevelId != ElementId.InvalidElementId) return e.LevelId;
            var level = new FilteredElementCollector(doc).OfClass(typeof(Level)).Cast<Level>().OrderBy(l => l.Elevation).FirstOrDefault();
            return level?.Id ?? ElementId.InvalidElementId;
        }

        private static string SegKey(Conduit c)
        {
            var curve = (c.Location as LocationCurve)?.Curve;
            if (curve == null) return Guid.NewGuid().ToString();
            string a = Key(curve.GetEndPoint(0)), b = Key(curve.GetEndPoint(1));
            return string.CompareOrdinal(a, b) <= 0 ? a + "|" + b : b + "|" + a;
        }

        private static string Key(XYZ p) => string.Format(CultureInfo.InvariantCulture, "{0:F3},{1:F3},{2:F3}", p.X, p.Y, p.Z);

        private static double ReadDouble(Element e, string name, double fallback = 0)
        {
            var p = e.LookupParameter(name);
            if (p == null) return fallback;
            return p.StorageType switch
            {
                StorageType.Double => p.AsDouble(),
                StorageType.Integer => p.AsInteger(),
                _ => fallback
            };
        }

        private static void SetDouble(Element e, string name, double value) => e.LookupParameter(name)?.Set(value);
        private static void SetInt(Element e, string name, int value) => e.LookupParameter(name)?.Set(value);
        private static void SetString(Element e, string name, string value) => e.LookupParameter(name)?.Set(value);
    }
}
