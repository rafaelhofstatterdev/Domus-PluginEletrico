using System;
using System.Collections.Generic;
using Autodesk.Revit.DB;

namespace DmEletrico.Core.Routing
{
    /// <summary>
    /// Gera um caminho ortogonal 3D entre dois pontos passando por uma "espinha"
    /// horizontal numa elevação fixa (requisito 3 — percurso horizontal + vertical).
    ///
    /// Sequência: dispositivo → sobe à espinha → corre em X → corre em Y → desce ao
    /// painel. Pontos coincidentes são removidos para não gerar trechos de
    /// comprimento zero.
    ///
    /// Puro (apenas geometria), sem dependência de Document — testável isoladamente.
    /// </summary>
    public static class OrthogonalRouter
    {
        private const double Tol = 1e-6;

        /// <param name="from">Ponto do conector do dispositivo (pés).</param>
        /// <param name="to">Ponto do conector do painel (pés).</param>
        /// <param name="spineElevation">Elevação da espinha horizontal (pés).</param>
        public static IList<XYZ> Route(XYZ from, XYZ to, double spineElevation)
        {
            var pontos = new List<XYZ>
            {
                from,
                new XYZ(from.X, from.Y, spineElevation),  // sobe até a espinha
                new XYZ(to.X,   from.Y, spineElevation),  // corre em X
                new XYZ(to.X,   to.Y,   spineElevation),  // corre em Y
                to                                        // desce ao painel
            };

            return Dedupe(pontos);
        }

        /// <summary>Roteamento direto: segmento único entre origem e destino.</summary>
        public static IList<XYZ> RouteDireto(XYZ from, XYZ to) => Dedupe(new List<XYZ> { from, to });

        /// <summary>
        /// Roteamento "pela parede/piso": percurso ortogonal mantido na altura dos
        /// dispositivos — horizontal no plano e vertical para vencer o desnível,
        /// sem subir até o teto. <paramref name="xPrimeiro"/> escolhe a ordem do "L"
        /// (corre em X antes de Y, ou o contrário); o comprimento é o mesmo, mas a
        /// ordem decide se o trecho continua o stub lateral do conector.
        /// </summary>
        public static IList<XYZ> RouteParede(XYZ from, XYZ to, bool xPrimeiro = true)
        {
            // Estritamente ortogonal (Manhattan): nunca diagonal, para hugar
            // parede/piso em vez de cruzar o vazio.
            var pontos = xPrimeiro
                ? new List<XYZ>
                {
                    from,
                    new XYZ(to.X, from.Y, from.Z), // corre em X na altura de origem
                    new XYZ(to.X, to.Y, from.Z),   // corre em Y na altura de origem
                    to                             // sobe/desce até o destino
                }
                : new List<XYZ>
                {
                    from,
                    new XYZ(from.X, to.Y, from.Z), // corre em Y na altura de origem
                    new XYZ(to.X, to.Y, from.Z),   // corre em X na altura de origem
                    to                             // sobe/desce até o destino
                };
            return Dedupe(pontos);
        }

        /// <summary>
        /// Roteamento "pelo teto": sobe à espinha, corre e desce.
        /// <paramref name="xPrimeiro"/> escolhe se corre em X ou em Y primeiro na espinha.
        /// </summary>
        public static IList<XYZ> RouteTeto(XYZ from, XYZ to, double spineElevation, bool xPrimeiro = true)
        {
            if (xPrimeiro) return Route(from, to, spineElevation);
            var pontos = new List<XYZ>
            {
                from,
                new XYZ(from.X, from.Y, spineElevation), // sobe à espinha
                new XYZ(from.X, to.Y,   spineElevation), // corre em Y
                new XYZ(to.X,   to.Y,   spineElevation), // corre em X
                to                                       // desce ao destino
            };
            return Dedupe(pontos);
        }

        /// <summary>
        /// Snapa um vetor ao eixo principal (±X, ±Y ou ±Z) mais próximo. Conectores
        /// de família raramente têm o eixo perfeitamente alinhado; sem este snap, o
        /// "stub" sairia numa direção quase-axial e a emenda com o trecho ortogonal
        /// não fecharia a 90°, fazendo o NewElbowFitting falhar (segmentos
        /// impossíveis / zigzag). Com o snap, todo segmento é axial e toda junção é
        /// reta (colinear → funde) ou exatamente 90° (cotovelo válido).
        /// </summary>
        public static XYZ PrincipalAxis(XYZ v)
        {
            if (v.IsZeroLength()) return XYZ.BasisZ;
            double ax = Math.Abs(v.X), ay = Math.Abs(v.Y), az = Math.Abs(v.Z);
            if (ax >= ay && ax >= az) return new XYZ(Math.Sign(v.X), 0, 0);
            if (ay >= ax && ay >= az) return new XYZ(0, Math.Sign(v.Y), 0);
            return new XYZ(0, 0, Math.Sign(v.Z));
        }

        /// <summary>Comprimento total (em pés) de um caminho.</summary>
        public static double Comprimento(IList<XYZ> pts)
        {
            double total = 0;
            for (int i = 0; i < pts.Count - 1; i++) total += pts[i].DistanceTo(pts[i + 1]);
            return total;
        }

        private static IList<XYZ> Dedupe(IList<XYZ> pts)
        {
            var result = new List<XYZ>();
            foreach (var p in pts)
            {
                if (result.Count == 0 || result[result.Count - 1].DistanceTo(p) > Tol)
                    result.Add(p);
            }
            return result;
        }
    }
}
