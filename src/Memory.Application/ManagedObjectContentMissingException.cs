namespace Memory.Application;

public sealed class ManagedObjectContentMissingException()
    : FileNotFoundException("Managed object content is unavailable.");
