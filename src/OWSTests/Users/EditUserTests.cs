using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using OWSData.Models;
using OWSData.Models.Composites;
using OWSData.Repositories.Interfaces;
using OWSManagement.Auth;
using OWSManagement.Controllers;
using OWSManagement.DTOs;
using OWSShared.Interfaces;
using Xunit;

namespace OWSTests.Users
{
    /// <summary>PUT /api/Users refuses a bad role, or any role on the caller's own account, before it writes anything.</summary>
    public class EditUserTests
    {
        private static readonly Guid Caller = Guid.NewGuid();

        private class CustomerGuid : IHeaderCustomerGUID
        {
            public Guid CustomerGUID { get; set; } = Guid.NewGuid();
        }

        /// <summary>Records the two writes an edit can make, in order; anything else returns default.</summary>
        public class FakeRepository : DispatchProxy
        {
            public readonly List<string> Writes = new List<string>();
            public SuccessAndErrorMessage UpdateUserResult = new SuccessAndErrorMessage { Success = true, ErrorMessage = "" };

            protected override object Invoke(MethodInfo targetMethod, object[] args)
            {
                switch (targetMethod.Name)
                {
                    case nameof(IUsersRepository.UpdateUser):
                        Writes.Add($"user {args[1]}");
                        return Task.FromResult(UpdateUserResult);
                    case nameof(IUsersRepository.UpdateUserRole):
                        Writes.Add($"role {args[1]} {args[2]}");
                        return Task.FromResult(new SuccessAndErrorMessage { Success = true, ErrorMessage = "" });
                    default:
                        return null;
                }
            }
        }

        /// <summary>The controller as a signed-in Admin whose account is <see cref="Caller"/> reaches it.</summary>
        private static (UsersController Controller, FakeRepository Users) Build()
        {
            IUsersRepository users = DispatchProxy.Create<IUsersRepository, FakeRepository>();
            UsersController controller = new UsersController(new CustomerGuid(), users)
            {
                ControllerContext = new ControllerContext
                {
                    HttpContext = new DefaultHttpContext
                    {
                        User = ConsoleAuth.CreatePrincipal(new ConsoleStaffUser { UserGUID = Caller, FirstName = "Admin", Role = UserRoles.Admin })
                    }
                }
            };
            return (controller, (FakeRepository)(object)users);
        }

        private static EditUserDTO Edit(Guid userGuid, string role) => new EditUserDTO
        {
            UserGUID = userGuid,
            FirstName = "New",
            LastName = "Name",
            Email = "new@example.com",
            Role = role
        };

        [Fact]
        public async Task UnknownRole_IsRefusedBeforeAnyWrite()
        {
            var (controller, users) = Build();

            SuccessAndErrorMessage result = await controller.Put(Edit(Guid.NewGuid(), "bogus"));

            Assert.False(result.Success);
            Assert.Contains("Unknown role: bogus", result.ErrorMessage);
            Assert.Empty(users.Writes);
        }

        [Theory]
        [InlineData(UserRoles.Player)]
        [InlineData("gm")]
        [InlineData(UserRoles.Admin)]
        public async Task OwnRole_IsRefusedBeforeAnyWrite(string role)
        {
            var (controller, users) = Build();

            SuccessAndErrorMessage result = await controller.Put(Edit(Caller, role));

            Assert.False(result.Success);
            Assert.Equal("You cannot change your own role.", result.ErrorMessage);
            Assert.Empty(users.Writes);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("  ")]
        public async Task OwnNameAndEmail_CanBeEditedWithoutARole(string role)
        {
            var (controller, users) = Build();

            SuccessAndErrorMessage result = await controller.Put(Edit(Caller, role));

            Assert.True(result.Success);
            Assert.Equal(new[] { $"user {Caller}" }, users.Writes);
        }

        [Fact]
        public async Task AnotherUsersRole_IsNormalizedAndWritten()
        {
            Guid other = Guid.NewGuid();
            var (controller, users) = Build();

            SuccessAndErrorMessage result = await controller.Put(Edit(other, "gm"));

            Assert.True(result.Success);
            Assert.Equal(new[] { $"user {other}", $"role {other} {UserRoles.GameMaster}" }, users.Writes);
        }

        [Fact]
        public async Task FailedNameAndEmailWrite_IsReturnedAndTheRoleIsNotWritten()
        {
            Guid other = Guid.NewGuid();
            var (controller, users) = Build();
            users.UpdateUserResult = new SuccessAndErrorMessage { Success = false, ErrorMessage = "User not found." };

            SuccessAndErrorMessage result = await controller.Put(Edit(other, UserRoles.Moderator));

            Assert.False(result.Success);
            Assert.Equal("User not found.", result.ErrorMessage);
            Assert.Equal(new[] { $"user {other}" }, users.Writes);
        }
    }
}
