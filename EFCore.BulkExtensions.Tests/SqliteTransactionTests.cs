using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace EFCore.BulkExtensions.Tests
{
    public class SqliteTransactionTests : IDisposable
    {
        private readonly SqliteConnection connection = new SqliteConnection("Data Source=:memory:");
        private readonly RowContext context;

        public SqliteTransactionTests()
        {
            connection.Open();
            context = new RowContext(connection);
            context.Database.EnsureCreated();
        }

        [Theory]
        [InlineData(false, 0)]
        [InlineData(false, 1)]
        [InlineData(false, 2)]
        [InlineData(true, 1)]
        [InlineData(true, 2)]
        public async Task CancellationLeavesNoCommittedRows(bool outputIdentity, int cancelAfter)
        {
            using (var source = new CancellationTokenSource())
            {
                if (cancelAfter == 0)
                    source.Cancel();

                var config = new BulkConfig { SqliteConnection = connection, NotifyAfter = 1, SetOutputIdentity = outputIdentity };
                int notifications = 0;
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => context.BulkInsertAsync(Rows(), config, _ =>
                {
                    if (++notifications == cancelAfter)
                        source.Cancel();
                }, source.Token));

                Assert.Equal(cancelAfter, notifications);
                Assert.Equal(0L, CountRows());
            }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ConstraintFailureRollsBackOwnedTransaction(bool outputIdentity)
        {
            var rows = Rows();
            rows[1].Name = rows[0].Name;
            var config = new BulkConfig { SqliteConnection = connection, SetOutputIdentity = outputIdentity };
            await Assert.ThrowsAsync<SqliteException>(() => context.BulkInsertAsync(rows, config));
            Assert.Equal(0L, CountRows());
            await context.BulkInsertAsync(Rows(), config);
            Assert.Equal(2L, CountRows());
        }

        [Theory]
        [InlineData(false, true)]
        [InlineData(true, true)]
        [InlineData(true, false)]
        public async Task CallerRetainsTransactionAfterWrite(bool cancel, bool supplyConnection)
        {
            using (var transaction = connection.BeginTransaction())
            using (var source = new CancellationTokenSource())
            {
                var config = new BulkConfig
                {
                    SqliteConnection = supplyConnection ? connection : null,
                    SqliteTransaction = transaction,
                    NotifyAfter = 1
                };
                if (cancel)
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                        context.BulkInsertAsync(Rows(), config, _ => source.Cancel(), source.Token));
                else
                    await context.BulkInsertAsync(Rows(), config);

                Assert.Equal(cancel ? 1L : 2L, CountRows(transaction));
                transaction.Rollback();
            }
            Assert.Equal(0L, CountRows());
        }

        [Fact]
        public void SynchronousUpdateRollsBackOnConstraintFailure()
        {
            var rows = Rows();
            var config = new BulkConfig { SqliteConnection = connection, SetOutputIdentity = true };
            context.BulkInsert(rows, config);
            rows[0].Name = "duplicate";
            rows[1].Name = "duplicate";
            config.SetOutputIdentity = false;
            Assert.Throws<SqliteException>(() => context.BulkUpdate(rows, config));

            using (var command = connection.CreateCommand())
            {
                command.CommandText = "SELECT COUNT(*) FROM Rows WHERE Name = 'duplicate'";
                Assert.Equal(0L, (long)command.ExecuteScalar());
            }
        }

        [Fact]
        public async Task IdentityValuesFollowInsertionOrder()
        {
            var rows = Rows();
            await context.BulkInsertAsync(rows, new BulkConfig { SqliteConnection = connection, SetOutputIdentity = true });
            Assert.Equal(1, rows[0].Id);
            Assert.Equal(2, rows[1].Id);
            Assert.Equal(2L, CountRows());
        }

        private long CountRows(SqliteTransaction transaction = null)
        {
            using (var command = connection.CreateCommand())
            {
                command.Transaction = transaction;
                command.CommandText = "SELECT COUNT(*) FROM Rows";
                return (long)command.ExecuteScalar();
            }
        }

        private static List<Row> Rows() => new List<Row> { new Row { Name = "first" }, new Row { Name = "second" } };

        public void Dispose()
        {
            context.Dispose();
            connection.Dispose();
        }

        public class RowContext : DbContext
        {
            public RowContext(SqliteConnection connection)
                : base(new DbContextOptionsBuilder<RowContext>().UseSqlite(connection).Options)
            {
            }

            public DbSet<Row> Rows { get; set; }

            protected override void OnModelCreating(ModelBuilder modelBuilder)
            {
                modelBuilder.Entity<Row>().HasIndex(row => row.Name).IsUnique();
            }
        }

        public class Row
        {
            public int Id { get; set; }
            public string Name { get; set; }
        }
    }
}
