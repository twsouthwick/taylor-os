namespace TayOs.Components.Panes;

public enum PaneGroup
{
    Main,
    Manage,
    /// <summary>Only reachable by a declared detail route, not from dashboard navigation.</summary>
    RouteOnly
}
