using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace TayOs.Data;

public static class DbPropertyStorage
{
    public const string JsonAnnotation = "TayOs:Json";
    public const string VectorAnnotation = "TayOs:Vector";

    /// <summary>Marks a serialized JSON property for mapping to the database's JSON storage.</summary>
    public static PropertyBuilder<T> AsJson<T>(this PropertyBuilder<T> property) =>
        property.HasAnnotation(JsonAnnotation, true);

    /// <summary>Marks an array of embedding values for the database's vector storage.</summary>
    public static PropertyBuilder<float[]> AsVector(this PropertyBuilder<float[]> property) =>
        property.HasAnnotation(VectorAnnotation, true);
}
