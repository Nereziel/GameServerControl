using System.Text.RegularExpressions;
using GameServerControl.Shared;

namespace GameServerControl.Agent.Config;

/// <summary>Allow only the vendor's literal return-table form, not executable custom Lua.</summary>
public static class ZomboidSpawnConfig
{
    private static readonly Regex Token = new("""\G(?:\s+|--[^\r\n]*|"(?:\\.|[^"\\])*"|'(?:\\.|[^'\\])*'|[A-Za-z_][A-Za-z0-9_]*|-?\d+(?:\.\d+)?|[{}(),=\[\];])""");
    public static void Validate(string content,string function)
    {
        if(content is null||content.Length>256*1024) throw new ArgumentException("Spawn file exceeds 256 KiB.");
        var tokens=new List<string>();
        for(var i=0;i<content.Length;)
        {
            var match=Token.Match(content,i);
            if(!match.Success||match.Index!=i) throw new ArgumentException("Unsupported Lua syntax in spawn file.");
            if(match.Value.StartsWith("--[",StringComparison.Ordinal)) throw new ArgumentException("Long Lua comments are not supported in spawn files.");
            i+=match.Length;
            if(!string.IsNullOrWhiteSpace(match.Value)&&!match.Value.StartsWith("--",StringComparison.Ordinal)) tokens.Add(match.Value);
        }
        var index=0;
        string Peek()=>index<tokens.Count?tokens[index]:"";
        string Next()=>index<tokens.Count?tokens[index++]:throw new ArgumentException("Incomplete spawn table.");
        void Expect(string token){if(Next()!=token)throw new ArgumentException("Expected "+token+" in spawn file.");}
        bool Identifier(string text)=>Regex.IsMatch(text,@"\A[A-Za-z_][A-Za-z0-9_]*\z");
        bool Quoted(string text)=>text.StartsWith('"')||text.StartsWith('\'');
        void Value(int depth)
        {
            if(depth>32) throw new ArgumentException("Spawn table is too deeply nested.");
            if(Peek()=="{"){Table(depth+1);return;}
            var value=Next();
            if(!Quoted(value)&&value!="true"&&value!="false"&&!Regex.IsMatch(value,@"\A-?\d+(\.\d+)?\z")) throw new ArgumentException("Only literal spawn values are supported.");
        }
        void Table(int depth)
        {
            Expect("{");
            while(Peek()!="}")
            {
                if(Peek()=="") throw new ArgumentException("Unclosed spawn table.");
                string? key=null;
                if(Peek()=="[") { Expect("[");key=Next();if(!Quoted(key)&&!Regex.IsMatch(key,@"\A\d+\z"))throw new ArgumentException("Invalid spawn table key.");Expect("]");Expect("="); }
                else if(Identifier(Peek())&&index+1<tokens.Count&&tokens[index+1]=="="){key=Next();Expect("=");}
                if(key is not null && Quoted(key))
                {
                    key=key[1..^1];
                    if(key.Contains('\\')) throw new ArgumentException("Escaped spawn table keys are not supported.");
                }
                if(key is "file" or "serverfile")
                {
                    var path=Peek();
                    if(!Quoted(path)) throw new ArgumentException("Spawn file reference must be a quoted relative path.");
                    path=path[1..^1];
                    if(path.Contains('\\')||path.Contains(':')||path.Contains("..")||path.StartsWith('/')||path.Any(char.IsControl) ||
                        (key=="file" && (!path.StartsWith("media/maps/",StringComparison.Ordinal)||!path.EndsWith("/spawnpoints.lua",StringComparison.Ordinal))) ||
                        (key=="serverfile" && (!path.EndsWith("_spawnpoints.lua",StringComparison.Ordinal)|| !ZomboidLayout.ValidName(path[..(path.Length - "_spawnpoints.lua".Length)]))))
                        throw new ArgumentException("Unsafe spawn file reference.");
                }
                Value(depth);
                if(Peek() is "," or ";") Next();
                else if(Peek()!="}") throw new ArgumentException("Expected separator in spawn table.");
            }
            Expect("}");
        }
        Expect("function");Expect(function);Expect("(");Expect(")");Expect("return");Table(0);Expect("end");
        if(index!=tokens.Count)throw new ArgumentException("Unexpected code after spawn table.");
    }

    public sealed record Files(string Regions,string Points);
    public static Files Read(ServerDef def)
    {
        var name=ZomboidLayout.Profile(def);
        string ReadFile(string suffix)
        {
            var path=ZomboidLayout.ConfigFile(def,name,suffix);
            if(!File.Exists(path))return "";
            if(new FileInfo(path).Length>256*1024)throw new ArgumentException("Spawn file exceeds 256 KiB.");
            return File.ReadAllText(path);
        }
        return new(ReadFile("_spawnregions.lua"),ReadFile("_spawnpoints.lua"));
    }
}
