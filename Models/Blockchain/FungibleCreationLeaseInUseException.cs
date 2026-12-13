namespace AZOA.WebAPI.Models.Blockchain;

/// <summary>Non-terminal: the chain still holds this creation's replay lease; wait out the window, then observe by creator and lease.</summary>
public sealed class FungibleCreationLeaseInUseException(string message) : Exception(message);
