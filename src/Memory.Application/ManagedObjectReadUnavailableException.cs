namespace Memory.Application;

public sealed class ManagedObjectReadUnavailableException()
    : IOException("Managed object storage is unavailable for reading.");
