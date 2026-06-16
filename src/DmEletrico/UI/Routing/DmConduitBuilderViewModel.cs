using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using DmEletrico.Core.Circuits;
using DmEletrico.Core.Routing;
using DmEletrico.UI.Setup;

namespace DmEletrico.UI.Routing
{
    public sealed class DiametroOption
    {
        public string Rotulo { get; }
        public double Valor { get; }
        public DiametroOption(string rotulo, double valor) { Rotulo = rotulo; Valor = valor; }
        public override string ToString() => Rotulo;
    }

    /// <summary>Um circuito que pode ser marcado/desmarcado para roteamento (item 9).</summary>
    public sealed class CircuitoOption : INotifyPropertyChanged
    {
        public LogicalCircuit Circuito { get; }

        public CircuitoOption(LogicalCircuit circuito, bool selecionado)
        {
            Circuito = circuito;
            _isSelected = selecionado;
        }

        private bool _isSelected;
        public bool IsSelected
        {
            get => _isSelected;
            set { if (_isSelected != value) { _isSelected = value; OnChanged(nameof(IsSelected)); } }
        }

        public string Rotulo =>
            $"{Circuito.Quadro} — circuito {Circuito.Numero}  ({Circuito.Dispositivos.Count} disp.)";

        public event PropertyChangedEventHandler? PropertyChanged;
        private void OnChanged(string nome) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nome));
    }

    /// <summary>ViewModel da janela "Construir Conduítes".</summary>
    public sealed class DmConduitBuilderViewModel : INotifyPropertyChanged
    {
        public DmConduitBuilderViewModel(IEnumerable<ConduitTypeOption> tiposConduite, IEnumerable<LogicalCircuit> circuitos)
        {
            TiposConduite = tiposConduite.ToList();
            TipoTetoPiso = TiposConduite.FirstOrDefault();
            TipoParede = TiposConduite.FirstOrDefault();
            Diametro = Diametros[0];

            Circuitos = new ObservableCollection<CircuitoOption>(
                circuitos.Where(c => c.Painel != null)
                         .Select(c => new CircuitoOption(c, true)));
        }

        public IReadOnlyList<ModoSelecao> Modos { get; } = new[]
        {
            ModoSelecao.CircuitosCompletos, ModoSelecao.DispositivosSelecionados
        };

        private ModoSelecao _modo = ModoSelecao.CircuitosCompletos;
        public ModoSelecao Modo
        {
            get => _modo;
            set { if (_modo != value) { _modo = value; OnChanged(nameof(Modo)); OnChanged(nameof(MostrarCircuitos)); } }
        }

        public IReadOnlyList<ConduitTypeOption> TiposConduite { get; }
        public ConduitTypeOption? TipoTetoPiso { get; set; }
        public ConduitTypeOption? TipoParede { get; set; }

        public IReadOnlyList<DiametroOption> Diametros { get; } = new[]
        {
            new DiametroOption("Calculado (NBR)", 0),
            new DiametroOption("16 mm", 16), new DiametroOption("20 mm", 20),
            new DiametroOption("25 mm", 25), new DiametroOption("32 mm", 32),
            new DiametroOption("40 mm", 40), new DiametroOption("50 mm", 50),
            new DiametroOption("60 mm", 60), new DiametroOption("75 mm", 75),
        };
        public DiametroOption Diametro { get; set; }

        // Caminho: o roteamento é sempre ortogonal e pelo menor percurso; a opção só
        // escolhe POR ONDE (parede, teto ou automático).
        public IReadOnlyList<CaminhoConduite> Caminhos { get; } = new[]
        {
            CaminhoConduite.Parede, CaminhoConduite.Teto, CaminhoConduite.Ambos
        };
        public CaminhoConduite Caminho { get; set; } = CaminhoConduite.Ambos;

        // ===== Seleção de circuitos (item 9) =====
        public ObservableCollection<CircuitoOption> Circuitos { get; }

        /// <summary>A lista de circuitos só faz sentido no modo "Circuitos completos".</summary>
        public bool MostrarCircuitos => Modo == ModoSelecao.CircuitosCompletos && Circuitos.Count > 0;

        public void MarcarTodos(bool valor)
        {
            foreach (var c in Circuitos) c.IsSelected = valor;
        }

        public IList<LogicalCircuit> CircuitosSelecionados()
            => Circuitos.Where(c => c.IsSelected).Select(c => c.Circuito).ToList();

        // ===== Prévia (item 9) =====
        private string _previaTexto = "Clique em “Pré-visualizar” para estimar trechos, curvas e comprimento sem criar nada.";
        public string PreviaTexto
        {
            get => _previaTexto;
            set { if (_previaTexto != value) { _previaTexto = value; OnChanged(nameof(PreviaTexto)); } }
        }

        public DmConduitBuilderViewModel WithDefaults()
        {
            Diametro = Diametros[0];
            return this;
        }

        public ConduitBuildOptions ToOptions() => new ConduitBuildOptions
        {
            Modo = Modo,
            TipoTetoPisoId = TipoTetoPiso?.Id ?? "",
            TipoParedeId = TipoParede?.Id ?? TipoTetoPiso?.Id ?? "",
            DiametroForcadoMm = Diametro?.Valor ?? 0,
            Caminho = Caminho
        };

        public event PropertyChangedEventHandler? PropertyChanged;
        private void OnChanged(string nome) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nome));
    }
}
