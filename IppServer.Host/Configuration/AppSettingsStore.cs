using System;
using System.IO;
using System.Runtime.Serialization.Json;
using System.Text;

namespace IppServer.Host.Configuration
{
    internal static class AppSettingsStore
    {
        private const string FileName = "appsettings.json";

        private static readonly DataContractJsonSerializer Serializer =
            new(typeof(AppSettings), new DataContractJsonSerializerSettings { UseSimpleDictionaryFormat = true });

        public static AppSettings Load()
        {
            var path = GetPath();

            if (!File.Exists(path))
            {
                return AppSettings.CreateDefault();
            }

            try
            {
                using (var stream = File.OpenRead(path))
                {
                    return (AppSettings)Serializer.ReadObject(stream);
                }
            }
            catch (Exception)
            {
                return AppSettings.CreateDefault();
            }
        }

        public static void Save(AppSettings settings)
        {
            var path = GetPath();
            Directory.CreateDirectory(Path.GetDirectoryName(path) ?? AppDomain.CurrentDomain.BaseDirectory);

            using (var stream = new MemoryStream())
            {
                Serializer.WriteObject(stream, settings);
                var json = Encoding.UTF8.GetString(stream.ToArray());
                File.WriteAllText(path, json);
            }
        }

        private static string GetPath()
        {
            return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, FileName);
        }
    }
}

