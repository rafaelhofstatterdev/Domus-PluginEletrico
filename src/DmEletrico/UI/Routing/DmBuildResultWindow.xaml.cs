using System.Collections.Generic;
using System.Linq;
using System.Windows;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using DmEletrico.Core.Routing;

namespace DmEletrico.UI.Routing
{
    /// <summary>
    /// Janela de resultado do Conduit Builder (item 8). Mostra o resumo e a lista de
    /// pontas que não fecharam ligação; um clique duplo (ou "Localizar") seleciona e
    /// enquadra o elemento no modelo para o usuário ir direto ao problema.
    /// </summary>
    public partial class DmBuildResultWindow : Window
    {
        private readonly UIDocument _uiDoc;

        public DmBuildResultWindow(ConduitBuildReport report, UIDocument uiDoc)
        {
            InitializeComponent();
            _uiDoc = uiDoc;
            DataContext = new DmBuildResultViewModel(report, uiDoc.Document);
        }

        private DmBuildResultViewModel Vm => (DmBuildResultViewModel)DataContext;

        private void OnLocalizarItem(object sender, RoutedEventArgs e)
        {
            if (ListaPendencias.SelectedItem is IssueItem item)
                Enquadrar(new List<ElementId> { item.Id });
        }

        private void OnLocalizarSelecionada(object sender, RoutedEventArgs e)
        {
            if (ListaPendencias.SelectedItem is IssueItem item)
                Enquadrar(new List<ElementId> { item.Id });
        }

        private void OnSelecionarTodas(object sender, RoutedEventArgs e)
            => Enquadrar(Vm.IdsPendentes);

        private void Enquadrar(IList<ElementId> ids)
        {
            var validos = ids.Where(id => _uiDoc.Document.GetElement(id) != null).ToList();
            if (validos.Count == 0) return;
            _uiDoc.Selection.SetElementIds(validos);
            _uiDoc.ShowElements(validos);
        }

        private void OnFechar(object sender, RoutedEventArgs e) => Close();
    }
}
