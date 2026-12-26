using System;
using System.Collections.Generic;
using System.Data.Common;
using Npgsql;
using Serilog;
using Serilog.Configuration;
using Serilog.Exceptions;
using Serilog.Exceptions.Core;
using Serilog.Exceptions.Filters;

namespace OWSData.Logging
{
    /// <summary>
    /// Exception details for the log without the values a failed query was run with. Npgsql attaches the failed command
    /// to the exception, and the stock WithExceptionDetails writes out every property it finds, bound parameters
    /// included: session GUIDs, owner tokens, join tickets, Steam ids.
    /// </summary>
    public static class PostgresExceptionLogging
    {
        /// <summary>
        /// WithExceptionDetails, with Npgsql exceptions cut down to <see cref="NpgsqlExceptionFilter"/>'s list.
        /// Call it before ReadFrom.Configuration: the first enricher to set ExceptionDetail wins, so a
        /// WithExceptionDetails listed in appsettings.json or the environment then adds nothing.
        /// </summary>
        public static LoggerConfiguration WithExceptionDetailsWithoutCommands(this LoggerEnrichmentConfiguration enrich)
        {
            return enrich.WithExceptionDetails(new DestructuringOptionsBuilder()
                .WithDefaultDestructurers()
                .WithFilter(new CompositeExceptionPropertyFilter(
                    DestructuringOptionsBuilder.IgnoreStackTraceAndTargetSiteExceptionFilter,
                    new NpgsqlExceptionFilter())));
        }

        /// <summary>
        /// Keeps only the listed properties of any Npgsql exception, at any depth of inner exceptions. A list of what to
        /// keep, so a property added by a later Npgsql stays out until someone adds it here. Left out on purpose:
        /// BatchCommand and CommandInProgress (the bound parameters), Detail, Where, Hint and InternalQuery (can quote
        /// row values), and Data (repeats those).
        /// </summary>
        private sealed class NpgsqlExceptionFilter : IExceptionPropertyFilter
        {
            private static readonly HashSet<string> Kept = new()
            {
                "Type", // added by Serilog.Exceptions
                nameof(Exception.HResult),
                nameof(Exception.Message),
                nameof(Exception.Source),
                nameof(Exception.InnerException),
                nameof(DbException.IsTransient),
                nameof(PostgresException.SqlState),
                nameof(PostgresException.Severity),
                nameof(PostgresException.SchemaName),
                nameof(PostgresException.TableName),
                nameof(PostgresException.ColumnName),
                nameof(PostgresException.DataTypeName),
                nameof(PostgresException.ConstraintName),
                nameof(PostgresException.Routine)
            };

            public bool ShouldPropertyBeFiltered(Exception exception, string propertyName, object value)
            {
                return exception is NpgsqlException && !Kept.Contains(propertyName);
            }
        }
    }
}
