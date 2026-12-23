using Microsoft.EntityFrameworkCore;

namespace TayOs.Data;

/// <summary>Recognizes a violation of one named foreign key, not unrelated write failures.</summary>
public interface IForeignKeyViolationDetector
{
    bool IsForeignKeyViolation(DbUpdateException exception, string constraintName);
}
