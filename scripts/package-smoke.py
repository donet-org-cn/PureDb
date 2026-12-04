"""Restore and exercise both actual packages from the local package output."""
import pathlib,re,subprocess,sys,uuid,xml.etree.ElementTree as ET
root=pathlib.Path(__file__).resolve().parents[1];version=ET.parse(root/'Directory.Build.props').findtext('.//Version')
p=root/'artifacts'/('package-smoke-'+uuid.uuid4().hex);p.mkdir(parents=True)
(p/'Smoke.csproj').write_text('<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net10.0</TargetFramework></PropertyGroup><ItemGroup>'+''.join('<PackageReference Include="'+n+'" Version="'+version+'" />' for n in ['PureDb','PureDb.SqliteCompatibility'])+'</ItemGroup></Project>')
(p/'Program.cs').write_text('''using PureDb;
using PureDb.AdoNet;
using System.Reflection;
Environment.SetEnvironmentVariable("SQLITE_LIBRARY", "nonexistent-native-sqlite-library");
string path=Path.Combine(AppContext.BaseDirectory,"store");
string export=Path.Combine(AppContext.BaseDirectory,"sqlite-exchange");
using(var db=new SqlDatabase(path)) {
 if(!File.Exists(path+".dbx") || File.Exists(path))throw new Exception("Packaged default database extension");
 db.ExecuteAsync("CREATE TABLE r(id INTEGER PRIMARY KEY,body JSON)").AsTask().GetAwaiter().GetResult();
 db.ExecuteAsync("INSERT INTO r VALUES(1,'{\\"age\\":25}')").AsTask().GetAwaiter().GetResult();
 if(!Equals(db.Query("SELECT json_extract(body,'$.age') FROM r WHERE id=1").Rows[0][0],25L))throw new Exception("JSON roundtrip");
 db.CreateFunction<long,long>("increment",value=>value+1);
 if(!Equals(db.Query("SELECT increment(json_extract(body,'$.age')) FROM r WHERE id=1").Rows[0][0],26L))throw new Exception("Packaged C# function");
 db.BackupEncrypted(path+".encrypted",DatabaseEncryption.FromPassword("test-only passphrase"));
}
using(var db=new SqlDatabase(path+".encrypted",new(){Storage=new(){Encryption=DatabaseEncryption.FromPassword("test-only passphrase")}})) {
 if(!Equals(db.Query("SELECT id FROM r").Rows.Single()[0],1L))throw new Exception("Packaged encrypted SQL backup");
 db.ExportSqlite(export);
}
if(!File.Exists(export) || File.Exists(export+".dbx"))throw new Exception("Packaged SQLite path");
using(var db=PureDb.SqliteCompatibility.SqliteCompatibility.Open(export,new(){LinuxExclusiveProcess=OperatingSystem.IsLinux()}))
 if(!Equals(db.Query("SELECT id FROM r").Rows.Single()[0],1L))throw new Exception("Packaged SQLite-compatible export");
using(var c=new PureDbConnection("Data Source="+path+";Access=Exclusive")) {
 c.CreateFunction<string,bool>("is_target",value=>value=="ok");
 c.Open(); using var tx=c.BeginTransaction();using var command=c.CreateCommand();command.Transaction=tx;
 command.CommandText="DELETE FROM r WHERE id=1 AND is_target('ok')";if(command.ExecuteNonQuery()!=1)throw new Exception("ADO delete/function");tx.Commit();
}
using(var db=new SqlDatabase(path+".dbx"))if(db.Query("SELECT id FROM r").Rows.Count!=0)throw new Exception("Reopen");
foreach(var a in new[]{typeof(Database).Assembly,Assembly.Load("PureDb.SqliteCompatibility")}) {
 if(a.GetTypes().SelectMany(t=>t.GetMethods(BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.Static|BindingFlags.Instance)).Any(m=>(m.Attributes&MethodAttributes.PinvokeImpl)!=0))throw new Exception("Unexpected native import");
}
Console.WriteLine("PASS actual packages: .dbx defaults, JSON/CRUD/ADO transaction/reopen, encrypted SQL backup and SQLite export");
''',encoding='utf-8')
subprocess.run(['dotnet','restore',str(p/'Smoke.csproj'),'--source',str(root/'artifacts/packages'),'--packages',str(p/'packages')],check=True)
subprocess.run(['dotnet','run','-c','Release','--no-restore','--project',str(p/'Smoke.csproj')],check=True)

if '--include-orm' in sys.argv[1:]:
    adapters = ['PureDb.EntityFrameworkCore', 'PureDb.FreeSql', 'PureDb.SqlSugar']
    examples = re.findall(r'```csharp\n(.*?)\n```', (root/'docs/ORM.md').read_text(encoding='utf-8'), re.S)
    config = p/'OrmNuGet.Config'
    settings = ET.Element('configuration')
    sources = ET.SubElement(settings, 'packageSources')
    ET.SubElement(sources, 'clear')
    ET.SubElement(sources, 'add', key='local', value=str(root/'artifacts/packages'))
    ET.SubElement(sources, 'add', key='nuget.org', value='https://api.nuget.org/v3/index.json')
    mappings = ET.SubElement(settings, 'packageSourceMapping')
    local = ET.SubElement(mappings, 'packageSource', key='local')
    ET.SubElement(local, 'package', pattern='PureDb')
    ET.SubElement(local, 'package', pattern='PureDb.*')
    ET.SubElement(ET.SubElement(mappings, 'packageSource', key='nuget.org'), 'package', pattern='*')
    ET.ElementTree(settings).write(config, encoding='utf-8', xml_declaration=True)
    for name, source in zip(adapters, examples[:3], strict=True):
        app = p/name
        app.mkdir()
        project = app/'Example.csproj'
        project.write_text(f'''<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType><TargetFramework>net10.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings><Nullable>enable</Nullable>
  </PropertyGroup>
  <ItemGroup><PackageReference Include="{name}" Version="{version}" /></ItemGroup>
</Project>''', encoding='utf-8')
        (app/'Program.cs').write_text(source, encoding='utf-8')
        subprocess.run(['dotnet','restore',str(project),'--configfile',str(config),'--packages',str(p/'packages')],check=True)
        assets = (app/'obj/project.assets.json').read_text(encoding='utf-8').lower()
        assert 'sqlitepclraw.bundle_' not in assets and 'sqlitepclraw.lib_' not in assets, name
        subprocess.run(['dotnet','run','-c','Release','--no-restore','--project',str(project)],cwd=app,check=True)
        assert len(list(app.glob('*.dbx'))) == 1, name
    print(f'PASS all three ORM packages installed independently from {version} nupkg files')
