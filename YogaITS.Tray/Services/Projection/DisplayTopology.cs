namespace YogaITS.Tray.Services.Projection;

internal readonly record struct DisplayEndpoint(AdapterLuid Adapter, uint Id);

internal readonly record struct DisplayPath(
    DisplayEndpoint Target, DisplayEndpoint Source, OutputTechnology Technology,
    DesktopPosition? Position, bool SupportsVirtualMode)
{
    internal bool IsBuiltIn => Technology is OutputTechnology.Internal or OutputTechnology.Lvds
        or OutputTechnology.DisplayPortEmbedded or OutputTechnology.UdiEmbedded;
}

internal sealed record DisplayTopology(DisplayPath[] Paths, ProjectionMode StoredMode)
{
    internal ProjectionMode? Classify(DisplayTopology? stored)
    {
        if (Paths.Length == 0)
        {
            return null;
        }

        if (Paths.Length == 1)
        {
            DisplayPath path = Paths[0];
            if (path.IsBuiltIn)
            {
                return ProjectionMode.Internal;
            }

            // On a desktop, the primary screen may be connected to an external port.
            if (stored is { StoredMode: ProjectionMode.Internal or ProjectionMode.External }
                && HasSameTargets(stored))
            {
                return stored.StoredMode;
            }

            return path.Technology == OutputTechnology.Other ? null : ProjectionMode.External;
        }

        ProjectionMode? layout = GetMultiDisplayLayout();
        if (layout.HasValue && stored is { StoredMode: ProjectionMode.Internal or ProjectionMode.External }
            && HasSameTargets(stored) && layout == stored.GetMultiDisplayLayout())
        {
            bool builtInOnly = stored.StoredMode == ProjectionMode.Internal;
            if (Paths.All(path => path.IsBuiltIn == builtInOnly))
            {
                return stored.StoredMode;
            }
        }

        return layout;
    }

    private bool HasSameTargets(DisplayTopology other)
    {
        return Paths.Length == other.Paths.Length
            && Paths.All(path => other.Paths.Any(saved => saved.Target == path.Target));
    }

    private ProjectionMode? GetMultiDisplayLayout()
    {
        DisplayPath reference = Paths.FirstOrDefault(path => path.Position.HasValue, Paths[0]);
        bool incomplete = false;

        foreach (DisplayPath path in Paths)
        {
            if (path.Source == reference.Source)
            {
                continue;
            }

            // Virtual clones can use separate sources with the same desktop origin.
            if (path.Position is { } position && reference.Position is { } referencePosition)
            {
                if (position != referencePosition)
                {
                    return ProjectionMode.Extend;
                }
            }
            else if (!path.SupportsVirtualMode && !reference.SupportsVirtualMode)
            {
                return ProjectionMode.Extend;
            }
            else
            {
                incomplete = true;
            }
        }

        return incomplete ? null : ProjectionMode.Clone;
    }
}
