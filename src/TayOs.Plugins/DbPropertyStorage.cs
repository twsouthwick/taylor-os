using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace TayOs.Data;

public static class DbPropertyStorage
{
    public const string JsonAnnotation = "TayOs:Json";

    /// <summary>Marks a serialized JSON property for mapping to the database's JSON storage.</summary>
    public static PropertyBuilder<T> AsJson<T>(this PropertyBuilder<T> property) =>
        property.HasAnnotation(JsonAnnotation, true);
}
