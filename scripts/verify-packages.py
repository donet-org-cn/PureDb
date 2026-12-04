"""Validate actual package identities, release version, license/readme, and managed-only deps."""
import hashlib,json,sys,xml.etree.ElementTree as ET,zipfile
from pathlib import Path
root=Path(__file__).resolve().parents[1];version=ET.parse(root/'Directory.Build.props').findtext('.//Version')
rows=[]
packages={'PureDb':set(),'PureDb.SqliteCompatibility':{'PureDb'}}
if '--include-orm' in sys.argv[1:]:
 packages.update({
  'PureDb.EntityFrameworkCore':{'PureDb','Microsoft.EntityFrameworkCore.Sqlite.Core'},
  'PureDb.FreeSql':{'PureDb','FreeSql.Provider.SqliteCore','Microsoft.Data.Sqlite.Core'},
  'PureDb.SqlSugar':{'PureDb','SqlSugarCoreNoDrive','Microsoft.Data.Sqlite.Core'},
 })
for name,expected_dependencies in packages.items():
 p=root/'artifacts/packages'/(name+'.'+version+'.nupkg')
 with zipfile.ZipFile(p) as z:
  tree=ET.fromstring(z.read(name+'.nuspec'));ns={'n':tree.tag.split('}')[0].lstrip('{')}
  meta=tree.find('n:metadata',ns)
  assert meta.findtext('n:id',namespaces=ns)==name
  assert meta.findtext('n:version',namespaces=ns)==version
  if version=='1.0.0':
   description=meta.findtext('n:description',namespaces=ns).lower()
   assert 'preview' not in description and 'release candidate' not in description
  assert meta.findtext('n:license',namespaces=ns)=='MIT'
  readme='README.md' if name in ('PureDb','PureDb.SqliteCompatibility') else 'ORM.md'
  assert meta.findtext('n:readme',namespaces=ns)==readme
  assert {readme,'LICENSE','THIRD-PARTY-NOTICES.md'}<=set(z.namelist())
  assert z.read(readme)==(root/readme if readme=='README.md' else root/'docs'/readme).read_bytes()
  assembly=z.read('lib/net10.0/'+name+'.dll')
  assert assembly==(root/'src'/name/'bin/Release/net10.0'/(name+'.dll')).read_bytes()
  documentation=ET.fromstring(z.read('lib/net10.0/'+name+'.xml'))
  assert any('\u4e00'<=c<='\u9fff' for c in ''.join(documentation.itertext())), 'Missing Chinese XML documentation'
  assert all(len(m.findall('summary'))<=1 for m in documentation.findall('./members/member')), 'Duplicate XML summaries in a partial type'
  deps={dep.get('id'):dep.get('version','') for dep in tree.findall('.//n:dependency',ns)}
  assert deps.keys()==expected_dependencies,(name,deps)
  if 'PureDb' in deps:assert version in deps['PureDb']
  assert not any('/native/' in n or n.endswith(('.so','.dylib','.exe')) for n in z.namelist())
 rows.append({'Package':p.name,'SHA256':hashlib.sha256(p.read_bytes()).hexdigest().upper()})
(root/'artifacts/packages/checksums.json').write_text(json.dumps(rows,indent=2))
print(f'PASS {len(packages)} managed-only packages, identities/dependencies/MIT/readme: {version}')
