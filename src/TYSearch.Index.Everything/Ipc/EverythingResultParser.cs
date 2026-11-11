using TYSearch.Core.Searching;
using TYSearch.Index.Everything.Native;

namespace TYSearch.Index.Everything.Ipc;

/// <summary>Decodes an EVERYTHING_IPC_LISTW reply byte buffer. Pure logic, no Win32 calls.</summary>
internal static class EverythingResultParser
{
    private const int HeaderSize = 28;
    private const int ItemSize = 12;
    private const uint FolderFlag = 0x00000001;

    public static SearchBatch Parse(byte[] reply, uint requestedOffset, string rawQuery)
    {
        if (reply.Length < HeaderSize)
        {
            throw new InvalidDataException($"Everything reply too short: {reply.Length} bytes");
        }

        uint totalFolders = unchecked((uint)BitConverter.ToInt32(reply, 0));
        uint totalFiles = unchecked((uint)BitConverter.ToInt32(reply, 4));
        uint totalItems = unchecked((uint)BitConverter.ToInt32(reply, 8));
        uint numFolders = unchecked((uint)BitConverter.ToInt32(reply, 12));
        uint numFiles = unchecked((uint)BitConverter.ToInt32(reply, 16));
        uint numItems = unchecked((uint)BitConverter.ToInt32(reply, 20));
        uint firstOffset = unchecked((uint)BitConverter.ToInt32(reply, 24));

        var hits = new List<SearchHit>((int)numItems);
        for (int i = 0; i < numItems; i++)
        {
            int itemOffset = HeaderSize + i * ItemSize;
            if (itemOffset + ItemSize > reply.Length)
            {
                throw new InvalidDataException($"Truncated item table at index {i}");
            }

            uint flags = unchecked((uint)BitConverter.ToInt32(reply, itemOffset));
            int nameOffset = BitConverter.ToInt32(reply, itemOffset + 4);
            int pathOffset = BitConverter.ToInt32(reply, itemOffset + 8);

            string name = SafeRead(reply, nameOffset);
            string path = SafeRead(reply, pathOffset);
            string fullPath = path.Length == 0 ? name : Path.Combine(path, name);

            hits.Add(new SearchHit
            {
                Name = name,
                Directory = path,
                FullPath = fullPath,
                IsFolder = (flags & FolderFlag) == FolderFlag
            });
        }

        _ = numFolders;
        _ = numFiles;
        return new SearchBatch(hits, totalItems, totalFolders, totalFiles, firstOffset == 0 ? requestedOffset : firstOffset, rawQuery);
    }

    private static string SafeRead(byte[] buffer, int offset)
    {
        if (offset < 0 || offset >= buffer.Length)
        {
            return string.Empty;
        }
        return EverythingNative.ReadWide(buffer, offset);
    }
}
