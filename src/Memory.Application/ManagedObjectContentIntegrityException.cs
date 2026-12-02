using System.Security.Cryptography;

namespace Memory.Application;

public sealed class ManagedObjectContentIntegrityException()
    : CryptographicException("Managed object content failed integrity validation.");
