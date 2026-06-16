using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Electrical;
using Autodesk.Revit.UI;
using Autodesk.Revit.UI.Selection;
using DmEletrico.Core;
using DmEletrico.Core.Circuits;
using DmEletrico.Core.Routing;
using DmEletrico.UI.Routing;
using DmEletrico.UI.Setup;

namespace DmEletrico.Commands
{
    /// <summary>
    /// Requisito 3 — Conduit Builder (atalho CB). Abre a janela de configuração (tipo
    /// de conduíte, diâmetro, caminho, modo de seleção e — no modo "Circuitos
    /// completos" — a lista de circuitos a rotear, com prévia). Constrói com barra de
    /// progresso cancelável e mostra o resultado numa janela clicável (Bloco B — UI/UX).
    /// </summary>
    [Autodesk.Revit.Attributes.Transaction(Autodesk.Revit.Attributes.TransactionMode.Manual)]
    public sealed class DmConduitBuilderCommand : DmCommandBase
    {
        private static readonly BuiltInCategory[] Terminais =
        {
            BuiltInCategory.OST_ElectricalFixtures,
            BuiltInCategory.OST_LightingFixtures,
            BuiltInCategory.OST_ElectricalEquipment
        };

        /// <summary>Configuração escolhida na última execução, reusada como padrão na sessão.</summary>
        private static ConduitBuildOptions? _configSessao;

        /// <summary>Redefine a configuração da sessão (usado pelo comando de reconfiguração).</summary>
        internal static void DefinirConfig(ConduitBuildOptions? options) => _configSessao = options;

        protected override Result Run(ExternalCommandData data, UIDocument uiDoc, Document doc)
        {
            var settings = DmProjectSettings.Read(doc);
            if (!settings.SetupConcluido)
            {
                TaskDialog.Show("DmEletrico", "Execute o Setup antes de construir os conduítes.");
                return Result.Cancelled;
            }

            var tipos = new FilteredElementCollector(doc)
                .OfClass(typeof(ConduitType))
                .Cast<ConduitType>()
                .Select(t => new ConduitTypeOption(t.Name, t.Id.Value.ToString()))
                .ToList();

            if (tipos.Count == 0)
            {
                TaskDialog.Show("DmEletrico", "Nenhum tipo de conduíte carregado no projeto. Carregue uma família de conduíte e tente de novo.");
                return Result.Cancelled;
            }

            var circuitos = LogicalCircuits.All(doc).Where(c => c.Painel != null).ToList();

            var vm = new DmConduitBuilderViewModel(tipos, circuitos).WithDefaults();
            AplicarConfigLembrada(vm);

            var window = new DmConduitBuilderWindow
            {
                DataContext = vm,
                // Prévia (dry-run): roda sem transação; o comando fornece o Document.
                Previsor = (opts, circs) => new ConduitBuilderService().Planejar(doc, settings, circs, opts)
            };
            if (window.ShowDialog() != true)
                return Result.Cancelled;

            _configSessao = vm.ToOptions();
            var options = vm.ToOptions();

            return options.Modo == ModoSelecao.DispositivosSelecionados
                ? ExecutarPorDispositivos(uiDoc, doc, settings, options)
                : ExecutarPorCircuitos(uiDoc, doc, settings, options, vm.CircuitosSelecionados());
        }

        /// <summary>Modo "Circuitos completos": progresso cancelável + resultado clicável.</summary>
        private static Result ExecutarPorCircuitos(
            UIDocument uiDoc, Document doc, DmProjectSettings settings,
            ConduitBuildOptions options, IList<LogicalCircuit> circuitos)
        {
            if (circuitos.Count == 0)
            {
                TaskDialog.Show("DmEletrico", "Nenhum circuito marcado para rotear.");
                return Result.Cancelled;
            }

            var progresso = new DmProgressWindow();
            progresso.Show();

            var service = new ConduitBuilderService();
            ConduitBuildReport report;
            bool cancelado;
            try
            {
                using (var tx = new Transaction(doc, "DmEletrico — Construir Conduítes"))
                {
                    tx.Start();
                    WarningSwallower.Apply(tx);
                    report = service.BuildForCircuits(doc, settings, circuitos, options,
                        onProgresso: (feitos, total) => progresso.Atualizar(feitos, total),
                        cancelado: () => progresso.Cancelado);
                    cancelado = progresso.Cancelado;
                    if (cancelado) tx.RollBack(); else tx.Commit();
                }
            }
            finally
            {
                progresso.Close();
            }

            if (cancelado)
            {
                TaskDialog.Show("DmEletrico", "Construção cancelada — nenhuma alteração foi mantida.");
                return Result.Cancelled;
            }

            MostrarResultado(uiDoc, report);
            return Result.Succeeded;
        }

        /// <summary>Modo "Dispositivos selecionados": conecta os dispositivos escolhidos.</summary>
        private static Result ExecutarPorDispositivos(
            UIDocument uiDoc, Document doc, DmProjectSettings settings, ConduitBuildOptions options)
        {
            var ids = DispositivosSelecionados(uiDoc, doc);
            if (ids.Count < 2)
            {
                var refs = uiDoc.Selection.PickObjects(ObjectType.Element, new TerminalFilter(),
                    "Selecione os dispositivos a conectar (ao menos dois) e pressione Concluir.");
                ids = refs.Select(r => r.ElementId).ToList();
            }
            if (ids.Count < 2)
            {
                TaskDialog.Show("DmEletrico", "Selecione ao menos dois dispositivos.");
                return Result.Cancelled;
            }
            options.Dispositivos = ids;
            uiDoc.Selection.SetElementIds(ids);
            uiDoc.ShowElements(ids);

            var service = new ConduitBuilderService();
            ConduitBuildReport report;
            using (var tx = new Transaction(doc, "DmEletrico — Construir Conduítes"))
            {
                tx.Start();
                WarningSwallower.Apply(tx);
                report = service.Build(doc, settings, options);
                tx.Commit();
            }

            MostrarResultado(uiDoc, report);
            return Result.Succeeded;
        }

        private static void MostrarResultado(UIDocument uiDoc, ConduitBuildReport report)
            => new DmBuildResultWindow(report, uiDoc).ShowDialog();

        /// <summary>Semeia a janela com a configuração da última execução (não a seleção de circuitos).</summary>
        private static void AplicarConfigLembrada(DmConduitBuilderViewModel vm)
        {
            if (_configSessao == null) return;
            vm.Modo = _configSessao.Modo;
            vm.Caminho = _configSessao.Caminho;
            vm.TipoTetoPiso = vm.TiposConduite.FirstOrDefault(t => t.Id == _configSessao.TipoTetoPisoId) ?? vm.TipoTetoPiso;
            vm.TipoParede = vm.TiposConduite.FirstOrDefault(t => t.Id == _configSessao.TipoParedeId) ?? vm.TipoParede;
            vm.Diametro = vm.Diametros.FirstOrDefault(d => d.Valor == _configSessao.DiametroForcadoMm) ?? vm.Diametro;
        }

        private static List<ElementId> DispositivosSelecionados(UIDocument uiDoc, Document doc)
            => uiDoc.Selection.GetElementIds().Where(id => EhTerminal(doc.GetElement(id))).ToList();

        private static bool EhTerminal(Element e)
        {
            var bic = (BuiltInCategory)(e.Category?.Id.Value ?? 0);
            return Terminais.Contains(bic);
        }

        private sealed class TerminalFilter : ISelectionFilter
        {
            public bool AllowElement(Element elem) => EhTerminal(elem);
            public bool AllowReference(Reference reference, XYZ position) => false;
        }
    }
}
