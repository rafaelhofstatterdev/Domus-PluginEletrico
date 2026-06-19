using System;
using System.Windows;
using System.Windows.Threading;

namespace DmEletrico.UI.Routing
{
    /// <summary>
    /// Janela de progresso do Conduit Builder (item 10). Mostrada de forma modeless
    /// durante a construção; como a API do Revit roda na thread de UI, o avanço é feito
    /// pelo callback de progresso, que chama <see cref="Atualizar"/> a cada circuito.
    /// Esse método BOMBEIA a fila do Dispatcher (prioridade Background), o que repinta a
    /// barra e processa o clique em "Cancelar" mesmo durante o laço de construção.
    /// </summary>
    public partial class DmProgressWindow : Window
    {
        /// <summary>Sinalizado quando o usuário clica em "Cancelar"; o serviço o consulta entre circuitos.</summary>
        public bool Cancelado { get; private set; }

        public DmProgressWindow()
        {
            InitializeComponent();
        }

        /// <summary>Atualiza a barra/rótulo e bombeia a fila de UI para repintar e captar o cancelamento.</summary>
        public void Atualizar(int feitos, int total)
        {
            Barra.Maximum = total <= 0 ? 1 : total;
            Barra.Value = feitos;
            Rotulo.Text = Cancelado
                ? "Cancelando…"
                : $"Circuito {feitos} de {total}";

            // Processa tudo que está pendente até a prioridade Background: render da
            // barra + eventos de input (o clique em Cancelar).
            Dispatcher.Invoke(DispatcherPriority.Background, new Action(() => { }));
        }

        private void OnCancelar(object sender, RoutedEventArgs e)
        {
            Cancelado = true;
            BotaoCancelar.IsEnabled = false;
            BotaoCancelar.Content = "Cancelando…";
            Rotulo.Text = "Cancelando…";
        }
    }
}
