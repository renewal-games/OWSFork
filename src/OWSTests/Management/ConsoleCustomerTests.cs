using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading.Tasks;
using OWSData.Repositories.Interfaces;
using OWSManagement.Auth;
using Xunit;

namespace OWSTests.Management
{
    public class ConsoleCustomerTests
    {
        private static readonly Guid Customer = Guid.NewGuid();

        [Fact]
        public void RetriesAfterDatabaseError_ThenKeepsTheCustomer()
        {
            int queries = 0;
            var console = new ConsoleCustomer("", Repository(() => ++queries == 1
                ? Task.FromException<IEnumerable<Guid>>(new TimeoutException("Database is starting"))
                : Task.FromResult<IEnumerable<Guid>>(new[] { Customer })));

            Assert.Throws<TimeoutException>(() => console.CustomerGUID);
            Assert.Equal(Customer, console.CustomerGUID);
            Assert.Equal(Customer, console.CustomerGUID);
            Assert.Equal(2, queries);
        }

        [Theory]
        [InlineData(0)]
        [InlineData(2)]
        public void RetriesUntilThereIsExactlyOneCustomer(int customersAtFirst)
        {
            var customers = new List<Guid>();
            for (int i = 0; i < customersAtFirst; i++) customers.Add(Guid.NewGuid());
            var console = new ConsoleCustomer("", Repository(() => Task.FromResult<IEnumerable<Guid>>(customers.ToArray())));

            var error = Assert.Throws<InvalidOperationException>(() => console.CustomerGUID);
            Assert.Contains($"the database has {customersAtFirst} customers", error.Message);

            customers.Clear();
            customers.Add(Customer);
            Assert.Equal(Customer, console.CustomerGUID);
        }

        [Fact]
        public void SuccessfulLookup_QueriesOnlyOnce()
        {
            int queries = 0;
            var console = new ConsoleCustomer("", Repository(() =>
            {
                queries++;
                return Task.FromResult<IEnumerable<Guid>>(new[] { Customer });
            }));

            for (int read = 0; read < 3; read++) Assert.Equal(Customer, console.CustomerGUID);
            Assert.Equal(1, queries);
        }

        private static IConsoleQueriesRepository Repository(Func<Task<IEnumerable<Guid>>> getCustomerGUIDs)
        {
            IConsoleQueriesRepository proxy = DispatchProxy.Create<IConsoleQueriesRepository, RepositoryProxy>();
            ((RepositoryProxy)(object)proxy).GetCustomerGUIDs = getCustomerGUIDs;
            return proxy;
        }

        public class RepositoryProxy : DispatchProxy
        {
            public Func<Task<IEnumerable<Guid>>> GetCustomerGUIDs { get; set; }

            protected override object Invoke(MethodInfo targetMethod, object[] args)
            {
                Assert.Equal(nameof(IConsoleQueriesRepository.GetCustomerGUIDs), targetMethod.Name);
                return GetCustomerGUIDs();
            }
        }
    }
}
