using System.Text;
using Microsoft.AspNetCore.Http;

namespace FishAgent;

// 只读取宿主已知日志的末尾，限制轮询时的磁盘读取和响应大小。
internal static class HostLogs {
	internal static IResult Read(string state,string source) {
		var name=source switch {
			"tray"=>"tray-host.log", "stdout"=>"host.log", "stderr"=>"host-error.log", _=>null
		};
		if(name==null)return Results.BadRequest();
		var path=Path.Combine(state,name);
		try {
			if((File.GetAttributes(path)&FileAttributes.ReparsePoint)!=0)return Results.BadRequest();
			using var file=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete);
			var size=file.Length;
			long start=Math.Max(0,size-64*1024);
			file.Position=start;
			var bytes=new byte[(int)(size-start)];
			var length=file.ReadAtLeast(bytes,bytes.Length,throwOnEndOfStream:false);
			var lines=Encoding.UTF8.GetString(bytes,0,length).Split('\n').Skip(start>0?1:0)
				.Select(line=>line.TrimEnd('\r')).Where(line=>line.Length>0).TakeLast(100).ToArray();
			return Results.Ok(new {source=name,available=true,size,modified=File.GetLastWriteTimeUtc(path),lines});
		} catch(FileNotFoundException) {
			return Results.Ok(new {source=name,available=false,lines=Array.Empty<string>()});
		}
	}
}
