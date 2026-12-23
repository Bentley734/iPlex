using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace MusicRoom
{
    internal sealed class VideoWatchStore : IDisposable
    {
        internal const string Dll = "iPlexSQLite3.dll";

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern IntPtr LoadLibraryEx(string path, IntPtr reserved, uint flags);

        internal static void Load(string path)
        {
            if (LoadLibraryEx(path, IntPtr.Zero, 0x0100 | 0x0800) == IntPtr.Zero)
                throw new InvalidOperationException("The video library database engine could not load.");
        }
        static readonly IntPtr Transient = new IntPtr(-1);
        IntPtr db;

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        static extern int sqlite3_open(byte[] path, out IntPtr db);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        static extern int sqlite3_close(IntPtr db);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        static extern int sqlite3_exec(IntPtr db, byte[] sql, IntPtr callback, IntPtr context, IntPtr error);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        static extern int sqlite3_prepare_v2(IntPtr db, byte[] sql, int bytes, out IntPtr statement, IntPtr tail);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        static extern int sqlite3_bind_text(IntPtr statement, int index, byte[] value, int bytes, IntPtr destructor);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        static extern int sqlite3_step(IntPtr statement);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        static extern int sqlite3_finalize(IntPtr statement);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        static extern IntPtr sqlite3_column_text(IntPtr statement, int column);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        static extern int sqlite3_column_bytes(IntPtr statement, int column);

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        static extern long sqlite3_column_int64(IntPtr statement, int column);

        internal VideoWatchStore(string folder)
        {
            try
            {
                if (sqlite3_open(Utf8(Path.Combine(folder, "VideoLibrary.sqlite")), out db) != 0 ||
                    sqlite3_exec(db, Utf8("CREATE TABLE IF NOT EXISTS watch_state (" +
                        "server_id TEXT NOT NULL, library_id TEXT NOT NULL, item_id TEXT NOT NULL, " +
                        "updated_at INTEGER NOT NULL, watched INTEGER NOT NULL, payload TEXT NOT NULL, " +
                        "PRIMARY KEY(server_id, library_id, item_id));"), IntPtr.Zero, IntPtr.Zero, IntPtr.Zero) != 0)
                    Dispose();
            }
            catch (DllNotFoundException) { }
            catch (EntryPointNotFoundException) { }
        }

        static byte[] Utf8(string value) { return Encoding.UTF8.GetBytes(value + "\0"); }

        void Statement(string sql, Action<IntPtr> action, params string[] parameters)
        {
            if (db == IntPtr.Zero) return;
            IntPtr statement;
            if (sqlite3_prepare_v2(db, Utf8(sql), -1, out statement, IntPtr.Zero) != 0) return;
            try
            {
                for (int index = 0; index < parameters.Length; index++)
                {
                    if (sqlite3_bind_text(statement, index + 1, Utf8(parameters[index]), -1, Transient) != 0) return;
                }
                action(statement);
            }
            finally { sqlite3_finalize(statement); }
        }

        internal void Save(string server, string library, string item, bool watched, string payload, bool explicitlyUnwatched = false, long viewedAt = 0)
        {
            // Playback sessions suppress late progress after completion. A new viewing
            // of a watched title must be able to save its own position.
            Statement("INSERT OR REPLACE INTO watch_state VALUES (?, ?, ?, COALESCE(NULLIF(?, '0'), strftime('%s','now')), ?, ?)",
                statement => sqlite3_step(statement),
                server, library, item, viewedAt.ToString(System.Globalization.CultureInfo.InvariantCulture),
                watched ? "1" : explicitlyUnwatched ? "-1" : "0", payload);
        }

        internal void AdoptLegacy(string server, string scope, long signedInAt)
        {
            if (signedInAt <= 0) return;
            Statement("UPDATE OR IGNORE watch_state SET server_id = ? WHERE server_id = ? AND updated_at > CAST(? AS INTEGER)",
                statement => sqlite3_step(statement), scope, server, signedInAt.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        internal void Clear(string server, string library, string item)
        {
            Statement("DELETE FROM watch_state WHERE server_id = ? AND library_id = ? AND item_id = ?",
                statement => sqlite3_step(statement), server, library, item);
        }

        internal HashSet<string> WatchedIds(string server, string library)
        {
            var result = new HashSet<string>();
            Statement("SELECT item_id FROM watch_state WHERE server_id = ? AND library_id = ? AND watched = 1",
                statement =>
                {
                    while (sqlite3_step(statement) == 100)
                    {
                        var pointer = sqlite3_column_text(statement, 0);
                        if (pointer != IntPtr.Zero) result.Add(Marshal.PtrToStringAnsi(pointer));
                    }
                }, server, library);
            return result;
        }

        internal Dictionary<string, object> Record(string server, string library, string item)
        {
            var records = Read("AND item_id = ?", server, library, item);
            return records.Count == 0 ? null : records[0];
        }

        internal List<Dictionary<string, object>> Records(string server, string library)
        {
            return Read("ORDER BY updated_at DESC, rowid DESC LIMIT 2000", server, library);
        }

        List<Dictionary<string, object>> Read(string suffix, params string[] parameters)
        {
            var result = new List<Dictionary<string, object>>();
            Statement("SELECT payload, updated_at FROM watch_state WHERE server_id = ? AND library_id = ? " + suffix,
                statement =>
                {
                    while (sqlite3_step(statement) == 100)
                    {
                        var pointer = sqlite3_column_text(statement, 0);
                        int length = sqlite3_column_bytes(statement, 0);
                        if (length <= 0 || length > 8192 || pointer == IntPtr.Zero) continue;
                        var bytes = new byte[length];
                        Marshal.Copy(pointer, bytes, 0, length);
                        try
                        {
                            var row = WindowsMediaService.Json().Deserialize<Dictionary<string, object>>(Encoding.UTF8.GetString(bytes));
                            if (row == null) continue;
                            row["updatedAt"] = sqlite3_column_int64(statement, 1);
                            result.Add(row);
                        }
                        catch (ArgumentException) { }
                        catch (InvalidOperationException) { }
                    }
                }, parameters);
            return result;
        }

        public void Dispose()
        {
            if (db != IntPtr.Zero)
            {
                sqlite3_close(db);
                db = IntPtr.Zero;
            }
        }
    }
}
