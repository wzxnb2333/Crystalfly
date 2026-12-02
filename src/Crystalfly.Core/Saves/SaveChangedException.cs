namespace Crystalfly.Core.Saves;

public sealed class SaveChangedException() : IOException("The save on disk has changed since it was opened.")
{
}
