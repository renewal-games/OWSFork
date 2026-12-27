using OWSData.Models;
using OWSData.Models.Composites;
using OWSData.Repositories.Interfaces;
using OWSManagement.DTOs;
using System;
using System.Threading.Tasks;

namespace OWSManagement.Requests.Users
{
    public class EditUserRequest
    {
        private readonly Guid _customerGuid;
        private readonly Guid _callerUserGuid;
        private EditUserDTO _editUserDTO { get; set; }
        private readonly IUsersRepository _usersRepository;

        /// <param name="callerUserGuid">The signed-in staff member making the edit, who may not change their own role.</param>
        public EditUserRequest(Guid customerGuid, Guid callerUserGuid, EditUserDTO editUserDTO, IUsersRepository usersRepository)
        {
            _customerGuid = customerGuid;
            _callerUserGuid = callerUserGuid;
            _editUserDTO = editUserDTO;
            _usersRepository = usersRepository;
        }

        public async Task<SuccessAndErrorMessage> Handle()
        {
            // Role is a separate write so that clients that never send it (the game, the
            // older console build) cannot blank it out by omission.
            bool changesRole = !string.IsNullOrWhiteSpace(_editUserDTO.Role);
            string normalizedRole = null;

            // Refuse a role before the first write, so a refused edit changes nothing.
            if (changesRole)
            {
                if (!UserRoles.TryNormalize(_editUserDTO.Role, out normalizedRole))
                {
                    return Refused($"Unknown role: {_editUserDTO.Role}. Valid roles are {string.Join(", ", UserRoles.All)}.");
                }

                // Same rule as PlayersController.SetRole.
                if (_editUserDTO.UserGUID == _callerUserGuid)
                {
                    return Refused("You cannot change your own role.");
                }
            }

            SuccessAndErrorMessage result = await _usersRepository.UpdateUser(_customerGuid, _editUserDTO.UserGUID,
                _editUserDTO.FirstName, _editUserDTO.LastName, _editUserDTO.Email);

            if (!result.Success || !changesRole)
            {
                return result;
            }

            return await _usersRepository.UpdateUserRole(_customerGuid, _editUserDTO.UserGUID, normalizedRole);
        }

        private static SuccessAndErrorMessage Refused(string reason)
        {
            return new SuccessAndErrorMessage { Success = false, ErrorMessage = reason };
        }
    }
}
