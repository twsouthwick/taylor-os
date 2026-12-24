namespace TayOs.Components.Panes;

/// <summary>Registers an approved image for the current owner without fetching it.</summary>
public interface ICardImageLinks
{
    const string RoutePrefix = "/card-images";

    Guid? Register(Uri source);
}
