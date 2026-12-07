using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;

namespace BssTray
{
    internal sealed class Sqlite : IDisposable
    {
        private const string Library = "winsqlite3.dll";
        private IntPtr db;

        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_open_v2(byte[] file, out IntPtr database, int flags, IntPtr vfs);

        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_busy_timeout(IntPtr database, int ms);

        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_close(IntPtr database);

        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_prepare_v2(IntPtr database, byte[] sql, int length, out IntPtr statement, IntPtr tail);

        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_bind_text(IntPtr statement, int index, byte[] value, int bytes, IntPtr destructor);

        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_step(IntPtr statement);

        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_finalize(IntPtr statement);

        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_column_count(IntPtr statement);

        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        private static extern IntPtr sqlite3_column_name(IntPtr statement, int i);

        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        private static extern IntPtr sqlite3_column_text(IntPtr statement, int i);

        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_column_bytes(IntPtr statement, int i);

        internal Sqlite(string path, bool write = false, bool create = false)
        {
            int code = sqlite3_open_v2(UTF8(path), out db, write ? (create ? 6 : 2) : 1, IntPtr.Zero);
            if (code != 0) { Dispose(); Check(code); }
            sqlite3_busy_timeout(db, 2500);
        }

        internal List<Dictionary<string, string>> Query(string sql, params string[] arguments)
        {
            IntPtr statement;
            Check(sqlite3_prepare_v2(db, UTF8(sql), -1, out statement, IntPtr.Zero));
            try
            {
                for (int i = 0; i < arguments.Length; i++)
                {
                    byte[] value = UTF8(arguments[i]);
                    Check(sqlite3_bind_text(statement, i + 1, value, value.Length - 1, new IntPtr(-1)));
                }
                var rows = new List<Dictionary<string, string>>();
                int code;
                while ((code = sqlite3_step(statement)) == 100)
                {
                    var row = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    for (int column = 0; column < sqlite3_column_count(statement); column++)
                        row.Add(Read(sqlite3_column_name(statement, column)), Read(sqlite3_column_text(statement, column), sqlite3_column_bytes(statement, column)));
                    rows.Add(row);
                }
                if (code != 101)
                    Check(code);
                return rows;
            }
            finally { sqlite3_finalize(statement); }
        }

        private static byte[] UTF8(string value) { return Encoding.UTF8.GetBytes((value ?? "") + '\0'); }

        private static string Read(IntPtr pointer, int length = -1)
        {
            if (pointer == IntPtr.Zero) return "";
            if (length < 0)
            {
                length = 0;
                while (Marshal.ReadByte(pointer, length) != 0) length++;
            }
            var bytes = new byte[length];
            Marshal.Copy(pointer, bytes, 0, length);
            return Encoding.UTF8.GetString(bytes);
        }

        private static void Check(int code)
        {
            if (code != 0)
                throw new AppNotice(Messages.SqliteError(code));
        }

        public void Dispose()
        {
            if (db == IntPtr.Zero) return;
            sqlite3_close(db);
            db = IntPtr.Zero;
        }
    }
}