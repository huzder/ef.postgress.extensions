using System.Linq.Expressions;

namespace ef.postgress.extensions;

// Opens a source-local SQL modification scope (locking, DML/RETURNING).
// Ordinary LINQ can compose over this source; only Consume closes WITH.
public sealed class SourceModifiedQueryable<T> : QueryableBuilder<T>
{
    internal SourceModifiedQueryable(Expression expression) : base(expression)
    {
    }
}
