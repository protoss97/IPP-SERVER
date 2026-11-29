using System;
using System.IO;
using System.Runtime.Serialization.Json;
using System.Text;

namespace IppServer.Host.Configuration
{
    internal static class AppSettingsStore
    {
        private const string FileName = "appsettings.json";
        private const string CompanyFolderName = "IppServer";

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
                var json = File.ReadAllText(path, Encoding.UTF8);
                var settings = Deserialize(json);
                Normalize(settings, json);
                return settings;
            }
            catch (Exception ex)
            {
                // 主文件损坏：先尝试用上次保存自动生成的 .bak 恢复，
                // 并把坏文件另存一份，绝不静默丢弃用户配置（原实现直接回落默认值）。
                try
                {
                    var backupPath = path + ".bak";
                    if (File.Exists(backupPath))
                    {
                        {
                            var backupJson = File.ReadAllText(backupPath, Encoding.UTF8);
                            var recovered = Deserialize(backupJson);
                            Normalize(recovered, backupJson);
                            Diagnostics.LogFile.Write("配置文件损坏，已从备份恢复：" + ex.Message);
                            return recovered;
                        }
                    }
                }
                catch
                {
                    // 备份也不可用，继续走下面的保底逻辑
                }

                try
                {
                    var brokenPath = path + ".bad-" + DateTime.Now.ToString("yyyyMMddHHmmss");
                    File.Copy(path, brokenPath, overwrite: true);
                    Diagnostics.LogFile.Write("配置文件读取失败，已备份为 " + brokenPath + "：" + ex.Message);
                }
                catch
                {
                    // 备份失败不影响启动
                }

                return AppSettings.CreateDefault();
            }
        }

        private static AppSettings Deserialize(string json)
        {
            using (var stream = new MemoryStream(Encoding.UTF8.GetBytes(json ?? string.Empty)))
            {
                return (AppSettings)Serializer.ReadObject(stream);
            }
        }

        /// <summary>
        /// 兼容旧配置文件：新增字段在老文件里不存在时，反序列化会得到 0，
        /// 这里按"缺省即默认值"补齐，避免老用户升级后自动重启功能被静默关闭。
        /// </summary>
        private static void Normalize(AppSettings settings, string json)
        {
            if (settings == null)
            {
                return;
            }

            json = json ?? string.Empty;

            if (json.IndexOf("ServiceRestartMinutes", StringComparison.OrdinalIgnoreCase) < 0)
            {
                settings.ServiceRestartMinutes = 60;
            }

            if (settings.ServiceRestartMinutes < 0)
            {
                // 负数视为禁用（0 也是禁用，但保持与老配置兼容）
                settings.ServiceRestartMinutes = 0;
            }
        }
        public static void Save(AppSettings settings)
        {
            var path = GetPath();
            Directory.CreateDirectory(Path.GetDirectoryName(path) ?? AppDomain.CurrentDomain.BaseDirectory);

            // 原子保存：先写临时文件，再整体替换，并保留上一版为 .bak。
            // 原实现直接 File.WriteAllText 覆盖，写到一半崩溃/断电会把配置写坏，
            // 而读取失败又会静默回落默认值 —— 等于用户配置被无声清空。
            var tempPath = path + ".tmp";
            var backupPath = path + ".bak";

            using (var stream = new MemoryStream())
            {
                using (var writer = JsonReaderWriterFactory.CreateJsonWriter(stream, Encoding.UTF8, ownsStream: false, indent: true))
                {
                    Serializer.WriteObject(writer, settings);
                    writer.Flush();
                }

                var json = Encoding.UTF8.GetString(stream.ToArray());
                File.WriteAllText(tempPath, json, new UTF8Encoding(false));
            }

            if (File.Exists(path))
            {
                File.Replace(tempPath, path, backupPath, ignoreMetadataErrors: true);
            }
            else
            {
                File.Move(tempPath, path);
            }
        }

        /// <summary>
        /// 获取配置文件完整路径（面向单位/服务器版本）：
        /// 使用公共应用数据目录：%ProgramData%\IppServer\appsettings.json
        /// </summary>
        public static string GetPath()
        {
            var baseDir = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
            var appDir = Path.Combine(baseDir, CompanyFolderName);
            return Path.Combine(appDir, FileName);
        }
    }
}

