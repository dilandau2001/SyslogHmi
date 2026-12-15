using System;
using System.Collections.Generic;

namespace SyslogHmi.Services
{
    /// <summary>Columns and rows of a query.</summary>
    /// <param name="Columns">Names of the columns.</param>
    /// <param name="Rows">Values, in the order of the columns. SQL NULL is <see cref="DBNull"/>.</param>
    /// <param name="Truncated">There were more rows than the limit.</param>
    public sealed record QueryResult(IReadOnlyList<string> Columns, IReadOnlyList<object[]> Rows, bool Truncated);
}
