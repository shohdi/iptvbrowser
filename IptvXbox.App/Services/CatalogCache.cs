using IptvXbox.App.Models;
using Newtonsoft.Json;
using System.IO;
using System.Threading;

namespace IptvXbox.App.Services
{
    internal static class CatalogCache
    {
        private const string FileName = "channels.json";

        public static CatalogResponse Load(string folder, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            string path = Path.Combine(folder, FileName);
            if (!File.Exists(path))
            {
                return null;
            }

            using (var stream = File.OpenText(path))
            using (var reader = new JsonTextReader(stream))
            {
                var serializer = new JsonSerializer { CheckAdditionalContent = true };
                var catalog = serializer.Deserialize<CatalogResponse>(reader);
                token.ThrowIfCancellationRequested();
                if ((catalog?.Live?.Count ?? 0) + (catalog?.Movies?.Count ?? 0) + (catalog?.Series?.Count ?? 0) == 0)
                {
                    throw new InvalidDataException("The saved catalog is empty.");
                }

                return catalog;
            }
        }

        public static void Save(string folder, CatalogResponse catalog, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Directory.CreateDirectory(folder);
            string path = Path.Combine(folder, FileName);
            string pending = path + ".tmp";

            // Finish writing beside the previous file before replacing it. A failed refresh
            // or an interrupted write must leave the last complete catalog readable.
            try
            {
                using (var stream = File.CreateText(pending))
                using (var writer = new JsonTextWriter(stream))
                {
                    new JsonSerializer().Serialize(writer, catalog);
                }

                token.ThrowIfCancellationRequested();
                if (File.Exists(path))
                {
                    File.Replace(pending, path, null);
                }
                else
                {
                    File.Move(pending, path);
                }
            }
            finally
            {
                if (File.Exists(pending))
                {
                    File.Delete(pending);
                }
            }
        }
    }
}
