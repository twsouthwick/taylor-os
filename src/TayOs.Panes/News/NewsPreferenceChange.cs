using TayOs.Models;

namespace TayOs.Components.Panes.News;

/// <summary>A requested topic or source preference; a null <see cref="Weight"/> clears it.</summary>
public sealed record NewsPreferenceChange(NewsPreferenceKind Kind, string Value, NewsPreferenceWeight? Weight);
