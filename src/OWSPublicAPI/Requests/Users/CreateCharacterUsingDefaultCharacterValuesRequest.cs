using Microsoft.AspNetCore.Mvc;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using OWSData.Models.Composites;
using OWSData.Repositories.Interfaces;
using OWSShared.Interfaces;
using OWSPublicAPI.DTOs;

namespace OWSPublicAPI.Requests.Users
{
    /// <summary>
    /// CreateCharacterRequest Handler
    /// </summary>
    /// <remarks>
    /// Handles api/Users/CreateCharacter requests.
    /// </remarks>
    public class CreateCharacterUsingDefaultCharacterValuesRequest
    {
        private readonly CreateCharacterUsingDefaultCharacterValuesDTO _createCharacterUsingDefaultCharacterValuesDTO;

        private readonly Guid _customerGUID;
        private readonly IUsersRepository _usersRepository;
        private readonly ICharactersRepository _charactersRepository;
        private readonly IPublicAPIInputValidation _publicAPIInputValidation;

        /// <summary>
        /// Constrcutor for CreateCharacterUsingDefaultCharacterValuesRequest
        /// </summary>
        /// <remarks>
        /// Injects the dependencies for the CreateCharacterUsingDefaultCharacterValuesRequest.
        /// </remarks>
        public CreateCharacterUsingDefaultCharacterValuesRequest(CreateCharacterUsingDefaultCharacterValuesDTO createCharacterUsingDefaultCharacterValuesDTO, 
            IUsersRepository usersRepository, ICharactersRepository charactersRepository,
            IPublicAPIInputValidation publicAPIInputValidation, IHeaderCustomerGUID customerGuid)
        {
            _createCharacterUsingDefaultCharacterValuesDTO = createCharacterUsingDefaultCharacterValuesDTO;
            _customerGUID = customerGuid.CustomerGUID;
            _usersRepository = usersRepository;
            _charactersRepository = charactersRepository;
            _publicAPIInputValidation = publicAPIInputValidation;
        }

        /// <summary>
        /// Handles the CreateCharacterRequest
        /// </summary>
        /// <remarks>
        /// Overrides IRequestHandler Handle().
        /// </remarks>
        public async Task<SuccessAndErrorMessage> Handle()
        {
            string characterName = _createCharacterUsingDefaultCharacterValuesDTO.CharacterName;
            string errorMessage = _publicAPIInputValidation.ValidateCharacterName(characterName);

            if (String.IsNullOrEmpty(errorMessage) && characterName.Contains("  "))
            {
                // Leave edge whitespace to the validator. Collapsing interior spaces can take a name below the minimum length.
                characterName = Regex.Replace(characterName, @"(?<=\S) {2,}(?=\S)", " ");
                errorMessage = _publicAPIInputValidation.ValidateCharacterName(characterName);
            }

            if (!String.IsNullOrEmpty(errorMessage))
            {
                SuccessAndErrorMessage successAndErrorMessage = new SuccessAndErrorMessage();
                successAndErrorMessage.Success = false;
                successAndErrorMessage.ErrorMessage = errorMessage;
                return successAndErrorMessage;
            }

            //Make sure Character Name is Unique
            var characterToLookup = await _charactersRepository.GetCharByCharName(_customerGUID, characterName);

            if (characterToLookup != null)
            {
                SuccessAndErrorMessage successAndErrorMessage = new SuccessAndErrorMessage();
                successAndErrorMessage.Success = false;
                successAndErrorMessage.ErrorMessage = CharacterCreationMessages.CharacterNameAlreadyExists;
                return successAndErrorMessage;
            }

            //Get User Session
            var userSession = await _usersRepository.GetUserSession(_customerGUID, _createCharacterUsingDefaultCharacterValuesDTO.UserSessionGUID);

            if (userSession == null || !userSession.UserGuid.HasValue)
            {
                SuccessAndErrorMessage successAndErrorMessage = new SuccessAndErrorMessage();
                successAndErrorMessage.Success = false;
                successAndErrorMessage.ErrorMessage = "Invalid User Session";
                return successAndErrorMessage;
            }

            SuccessAndErrorMessage result = await _usersRepository.CreateCharacterUsingDefaultCharacterValues(_customerGUID, userSession.UserGuid.Value,
                characterName, _createCharacterUsingDefaultCharacterValuesDTO.DefaultSetName);

            if (result == null || !result.Success)
            {
                // The repository puts raw exception text in ErrorMessage; only pass through messages meant for players.
                return new SuccessAndErrorMessage()
                {
                    Success = false,
                    ErrorMessage = IsPlayerFacingMessage(result?.ErrorMessage)
                        ? result.ErrorMessage
                        : CharacterCreationMessages.CharacterCreationFailed
                };
            }

            return new SuccessAndErrorMessage() { Success = true, ErrorMessage = "" };
        }

        private static bool IsPlayerFacingMessage(string errorMessage) =>
            errorMessage == CharacterCreationMessages.UnknownDefaultCharacterSet
            || errorMessage == CharacterCreationMessages.CharacterNameAlreadyExists;
    }
}
