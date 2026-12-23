using System;
using System.Globalization;
using Vintagestory.API.MathTools;

namespace CompanionsMod
{
    /// <summary>
    /// Solo sobrecoste del navegador: no crea aristas ni cambia su legalidad.
    /// La red neuronal de navegación sigue aprendiendo fallos de ejecución; este coste
    /// adaptativo añade memoria compacta por forma de terreno y se persiste por compañero.
    /// </summary>
    public partial class CompanionWorker
    {
        const string NavTerrainWeightsAttribute = "companion:navTerrainWeights";
        readonly float[] navShapeWeight = { 1.6f, 1.3f, 1.1f, 0.45f, 0.15f, 0.8f };
        bool navTerrainWeightsLoaded;

        double TerrainEdgePenalty(NodeRec from, Edge edge)
        {
            if (from == null) return 0d;
            LoadNavTerrainWeights();
            int y = (int)Math.Floor(edge.Surface + 0.001d);
            TerrainColumn column = ReadTerrainColumn(edge.X, y, edge.Z);
            if (!column.Observed) return 0d;

            double rise = edge.Surface - from.Surface;
            double penalty = column.Hazard ? 2.4d : 0d;
            // El peso 0 se aprendió para evitar que las rutas terrestres crucen
            // líquidos. Una arista marcada Water ya fue validada como columna de
            // agua nadable por el grafo mixto; penalizarla aquí duplicaría ese veto
            // y podría hacer que el combate prefiriera rutas terrestres artificialmente.
            if (!edge.Water && (column.Liquid || column.Shape == TerrainShape.Lake))
                penalty += navShapeWeight[0];
            if (column.Shape == TerrainShape.Hole || rise < -2.5d) penalty += navShapeWeight[1];
            if (column.Shape == TerrainShape.Cliff || rise > 2.5d) penalty += navShapeWeight[2];
            if (column.Tree) penalty += navShapeWeight[3];
            if (column.Shape == TerrainShape.Hill) penalty += navShapeWeight[4];
            if (column.Shape == TerrainShape.Mountain) penalty += navShapeWeight[5];
            return penalty;
        }

        void NoteNavTerrainOutcome(int x, int y, int z, double verticalDelta, bool failed)
        {
            TerrainColumn column = ReadTerrainColumn(x, y, z);
            if (!column.Observed) return;
            int index = -1;
            if (column.Liquid || column.Shape == TerrainShape.Lake) index = 0;
            else if (column.Shape == TerrainShape.Hole || verticalDelta < -2.5d) index = 1;
            else if (column.Shape == TerrainShape.Cliff || verticalDelta > 2.5d) index = 2;
            else if (column.Tree) index = 3;
            else if (column.Shape == TerrainShape.Hill) index = 4;
            else if (column.Shape == TerrainShape.Mountain) index = 5;
            if (index < 0) return;

            LoadNavTerrainWeights();
            float next = navShapeWeight[index] + (failed ? 0.04f : -0.015f);
            navShapeWeight[index] = Math.Max(0.05f, Math.Min(3f, next));
            SaveNavTerrainWeights();
        }

        void LoadNavTerrainWeights()
        {
            if (navTerrainWeightsLoaded) return;
            navTerrainWeightsLoaded = true;
            string raw = entity?.Attributes?.GetString(NavTerrainWeightsAttribute, "");
            if (string.IsNullOrWhiteSpace(raw)) return;
            string[] values = raw.Split(';');
            for (int i = 0; i < Math.Min(values.Length, navShapeWeight.Length); i++)
            {
                if (float.TryParse(values[i], NumberStyles.Float, CultureInfo.InvariantCulture, out float value)
                    && !float.IsNaN(value) && !float.IsInfinity(value))
                    navShapeWeight[i] = Math.Max(0.05f, Math.Min(3f, value));
            }
        }

        void SaveNavTerrainWeights()
        {
            if (entity?.Attributes == null) return;
            entity.Attributes.SetString(NavTerrainWeightsAttribute,
                string.Join(";", Array.ConvertAll(navShapeWeight,
                    value => value.ToString("0.0000", CultureInfo.InvariantCulture))));
        }

        void SaveNavTerrainLearning()
        {
            LoadNavTerrainWeights();
            SaveNavTerrainWeights();
        }
    }
}
