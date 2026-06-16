using System;
using System.Collections.Generic;
using System.Windows;
using DmEletrico.Core.Circuits;
using DmEletrico.Core.Routing;

namespace DmEletrico.UI.Routing
{
    public partial class DmConduitBuilderWindow : Window
    {
        /// <summary>
        /// Calcula a prévia (dry-run). Fornecido pelo comando, que tem acesso ao
        /// Document — a janela não conhece o modelo (item 9).
        /// </summary>
        public Func<ConduitBuildOptions, IList<LogicalCircuit>, ConduitPlano>? Previsor { get; set; }

        public DmConduitBuilderWindow()
        {
            InitializeComponent();
        }

        private DmConduitBuilderViewModel Vm => (DmConduitBuilderViewModel)DataContext;

        private void OnAplicar(object sender, RoutedEventArgs e)
        {
            DialogResult = true;
            Close();
        }

        private void OnPrevisualizar(object sender, RoutedEventArgs e)
        {
            if (Previsor == null) return;
            var selecionados = Vm.CircuitosSelecionados();
            if (selecionados.Count == 0) { Vm.PreviaTexto = "Nenhum circuito marcado."; return; }
            try
            {
                Vm.PreviaTexto = Previsor(Vm.ToOptions(), selecionados).ToString();
            }
            catch (Exception ex)
            {
                Vm.PreviaTexto = "Falha na prévia: " + ex.Message;
            }
        }

        private void OnMarcarTodos(object sender, RoutedEventArgs e) => Vm.MarcarTodos(true);
        private void OnMarcarNenhum(object sender, RoutedEventArgs e) => Vm.MarcarTodos(false);
    }
}
