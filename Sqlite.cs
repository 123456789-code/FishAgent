using System.Reflection;
using System.Runtime.InteropServices;

namespace FishAgent;

// 封装系统 SQLite 库，供宿主读写本地数据库。
internal sealed class Sqlite : IDisposable {
	private readonly IntPtr Handle;
	private const string LIB = "fish_sqlite";
	// 定义 SQLite 返回一行查询结果时的回调签名。
	[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
	private delegate int Callback(IntPtr unused, int count, IntPtr values, IntPtr names);
	// 打开本地 SQLite 数据库句柄。
	[DllImport(LIB, CallingConvention = CallingConvention.Cdecl)]
	private static extern int sqlite3_open_v2([MarshalAs(UnmanagedType.LPUTF8Str)] string path, out IntPtr db, int flags, IntPtr vfs);
	// 执行 SQL 并逐行回调查询结果。
	[DllImport(LIB, CallingConvention = CallingConvention.Cdecl)]
	private static extern int sqlite3_exec(IntPtr db, [MarshalAs(UnmanagedType.LPUTF8Str)] string sql, Callback? callback, IntPtr arg, out IntPtr error);
	// 释放 SQLite 分配的错误信息。
	[DllImport(LIB, CallingConvention = CallingConvention.Cdecl)]
	private static extern void sqlite3_free(IntPtr data);
	// 关闭原生数据库句柄。
	[DllImport(LIB, CallingConvention = CallingConvention.Cdecl)]
	private static extern int sqlite3_close(IntPtr db);

	// 按操作系统选择原生 SQLite 库。
	static Sqlite() {
		NativeLibrary.SetDllImportResolver(typeof(Sqlite).Assembly, (name, assembly, search_path) =>
			name == LIB ? NativeLibrary.Load(OperatingSystem.IsWindows() ? "winsqlite3.dll" : OperatingSystem.IsMacOS() ? "libsqlite3.dylib" : "libsqlite3.so.0", assembly, DllImportSearchPath.System32 | DllImportSearchPath.SafeDirectories) : IntPtr.Zero);
	}

	// 打开数据库并设置锁等待和安全删除选项。
	public Sqlite(string file) {
		if (sqlite3_open_v2(file, out Handle, 6, IntPtr.Zero) != 0) {
			sqlite3_close(Handle);
			throw new IOException("Cannot open memory database.");
		}
		Query("PRAGMA busy_timeout=5000; PRAGMA secure_delete=ON;");
	}

	// 将文本转义为 SQLite 字符串字面量。
	public static string Literal(string value) {
		if (value.Contains('\0')) throw new ArgumentException("NUL in memory text");
		return $"'{value.Replace("'", "''")}'";
	}

	// 执行 SQL，将返回的行转换成按列名索引的字典。
	public List<Dictionary<string,string>> Query(string sql) {
		var rows = new List<Dictionary<string,string>>();
		// 将原生回调中的列名和值复制到托管结果集。
		int Collect(IntPtr unused, int count, IntPtr values, IntPtr names) {
			var row = new Dictionary<string,string>();
			for (var i = 0; i < count; i++) {
				row[Marshal.PtrToStringUTF8(Marshal.ReadIntPtr(names, i * IntPtr.Size))!] = Marshal.PtrToStringUTF8(Marshal.ReadIntPtr(values, i * IntPtr.Size)) ?? "";
			}
			rows.Add(row);
			return 0;
		}
		if (sqlite3_exec(Handle, sql, Collect, IntPtr.Zero, out var error) != 0) {
			var reason = Marshal.PtrToStringUTF8(error);
			sqlite3_free(error);
			throw new IOException($"Memory database: {reason}");
		}
		return rows;
	}

	// 释放数据库连接。
	public void Dispose() => sqlite3_close(Handle);
}
