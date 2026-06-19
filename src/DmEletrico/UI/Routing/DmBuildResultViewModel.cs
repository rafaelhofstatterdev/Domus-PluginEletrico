using System.Collections.Generic;
using System.Linq;
using System.Windows.Media;
using Autodesk.Revit.DB;
using DmEletrico.Core.Routing;

namespace DmEletrico.UI.Routing
{
    /// <summary>Uma ponta que não fechou ligação — clicável na janela de resultado (item 8).</summary>
    public sealed class IssueItem
    {
        public ElementId Id { get; }
        public string Rotulo { get; }
        public IssueItem(ElementId id, string rotulo) { Id = id; Rotulo = rotulo; }
        public override string ToString() => Rotulo;
    }

    /// <summary>
    /// ViewModel da janela de resultado do Conduit Builder (item 8). Expõe o resumo, a
    /// lista de pontas soltas (clicáveis → zoom) e os avisos, com cores conforme o
    /// estado (verde quando tudo conectou, vermelho quando há pendência).
    /// </summary>
    public sealed class DmBuildResultViewModel
    {
        public DmBuildResultViewModel(ConduitBuildReport report, Document doc)
        {
            Circuitos = report.CircuitosProcessados;
            Conduites = report.ConduitesCriados;
            Curvas = report.CurvasCriadas;
            Conexoes = report.Conexoes;
            Falhas = report.ConexoesFalhas;
            Compartilhados = report.TrechosCompartilhados;

            Pendencias = report.ElementosNaoConectados
                .Distinct()
                .Select(id => new IssueItem(id, RotuloDe(doc, id)))
                .ToList();

            Avisos = report.Avisos.ToList();
        }

        public int Circuitos { get; }
        public int Conduites { get; }
        public int Curvas { get; }
        public int Conexoes { get; }
        public int Falhas { get; }
        public int Compartilhados { get; }

        public IReadOnlyList<IssueItem> Pendencias { get; }
        public IReadOnlyList<string> Avisos { get; }

        public bool TemPendencias => Pendencias.Count > 0;
        public bool TemAvisos => Avisos.Count > 0;

        public bool Sucesso => Falhas == 0;
        public string StatusTexto => Sucesso
            ? "Tudo conectado — nenhuma ponta solta."
            : $"{Falhas} ponta(s) não fecharam ligação. Clique para localizar no modelo.";

        public Brush StatusCor => Sucesso
            ? new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x1E, 0x7E, 0x34))   // verde
            : new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xC0, 0x39, 0x2B));  // vermelho

        public string FalhasTexto => Falhas == 0 ? "0" : Falhas.ToString();
        public Brush FalhasCor => Falhas == 0
            ? new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x1E, 0x7E, 0x34))
            : new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xC0, 0x39, 0x2B));

        public IList<ElementId> IdsPendentes => Pendencias.Select(p => p.Id).ToList();

        private static string RotuloDe(Document doc, ElementId id)
        {
            var e = doc.GetElement(id);
            if (e == null) return $"Elemento {id} (removido)";
            var categoria = e.Category?.Name ?? "Elemento";
            var nome = string.IsNullOrWhiteSpace(e.Name) ? "" : $" · {e.Name}";
            return $"{categoria}{nome}  (id {id})";
        }
    }
}
