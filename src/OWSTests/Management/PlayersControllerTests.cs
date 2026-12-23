using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using OWSData.Models;
using OWSData.Models.Composites;
using OWSData.Repositories.Interfaces;
using OWSManagement.Auth;
using OWSManagement.Controllers;
using OWSShared.Options;
using Xunit;

namespace OWSTests.Management
{
    public class PlayersControllerTests
    {
        private readonly Guid _customer = Guid.NewGuid();
        private readonly Guid _moderator = Guid.NewGuid();
        private readonly Guid _player = Guid.NewGuid();
        private readonly List<string> _writes = new();

        [Theory]
        [InlineData(true, UserRoles.Moderator)]
        [InlineData(true, UserRoles.Player)] // The console cookie can outlive a role change.
        [InlineData(false, UserRoles.Moderator)]
        [InlineData(false, UserRoles.Admin)]
        public async Task ModeratorCannotRevokeOwnOrEqualOrHigherRankMute(bool self, string role)
        {
            Guid target = self ? _moderator : _player;
            var controller = CreateController(target, role);

            Assert.IsType<BadRequestObjectResult>(await controller.RevokeSanction(target, 1));
            Assert.Empty(_writes);
        }

        [Fact]
        public async Task ModeratorCanRevokePlayerMute()
        {
            var controller = CreateController(_player, UserRoles.Player);

            Assert.IsType<OkObjectResult>(await controller.RevokeSanction(_player, 1));
            Assert.Equal(new[] { "Revoke", "unmute Ada" }, _writes);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task OfflineWarningRefusesUnownedOrMissingCharacter(bool missing)
        {
            var controller = CreateController(_player, UserRoles.Player, offline: true, owner: missing ? null : _moderator);

            Assert.IsType<BadRequestObjectResult>(await controller.AddSanction(_player, Warning()));
            Assert.Empty(_writes);
        }

        [Fact]
        public async Task OfflineWarningQueuesForOwnedCharacter()
        {
            var controller = CreateController(_player, UserRoles.Player, offline: true, owner: _player);

            Assert.IsType<OkObjectResult>(await controller.AddSanction(_player, Warning()));
            Assert.Equal(new[] { "Add", "warn Ada" }, _writes);
        }

        private static PlayersController.SanctionInput Warning() =>
            new() { Kind = SanctionKinds.Warn, CharacterName = "Ada", Reason = "Spam" };

        private PlayersController CreateController(Guid target, string role, bool offline = false, Guid? owner = null)
        {
            T Repository<T>()
            {
                T proxy = DispatchProxy.Create<T, RepositoryStub>();
                ((RepositoryStub)(object)proxy).Handle = (method, args) =>
                {
                    Assert.Equal(_customer, args[0]);
                    switch (method)
                    {
                        case nameof(IConsoleQueriesRepository.GetAccount):
                            Assert.Equal(target, args[1]);
                            return Task.FromResult(new ConsoleAccountRow { UserGUID = target, Role = role });
                        case nameof(IConsoleQueriesRepository.GetOnlineCharacterNames):
                            return Task.FromResult<IEnumerable<string>>(offline ? Array.Empty<string>() : new[] { "Ada" });
                        case nameof(ISanctionsRepository.GetById):
                            return Task.FromResult(new Sanction { Kind = SanctionKinds.Mute });
                        case nameof(ISanctionsRepository.GetUserForCharacter):
                            Assert.Equal("Ada", args[1]);
                            return Task.FromResult(owner);
                        case nameof(ISanctionsRepository.Revoke):
                            _writes.Add(method);
                            return Task.FromResult(true);
                        case nameof(ISanctionsRepository.Add):
                            _writes.Add(method);
                            return Task.FromResult(1L);
                        case nameof(IZoneOpsRepository.AddCommand):
                            _writes.Add($"{args[3]} {args[2]}");
                            return Task.FromResult(1L);
                        default:
                            throw new NotSupportedException(method);
                    }
                };
                return proxy;
            }

            var queries = Repository<IConsoleQueriesRepository>();
            var moderator = new ConsoleStaffUser { UserGUID = _moderator, Role = UserRoles.Moderator };
            return new PlayersController(queries, Repository<ISanctionsRepository>(), Repository<IZoneOpsRepository>(),
                null, null, null, null, null, new OptionsWrapper<ManagementOptions>(new()), new ConsoleCustomer(_customer.ToString(), queries))
            {
                ControllerContext = new ControllerContext
                {
                    HttpContext = new DefaultHttpContext { User = ConsoleAuth.CreatePrincipal(moderator) }
                }
            };
        }

        public class RepositoryStub : DispatchProxy
        {
            public Func<string, object[], object> Handle { get; set; }
            protected override object Invoke(MethodInfo method, object[] args) => Handle(method.Name, args);
        }
    }
}
