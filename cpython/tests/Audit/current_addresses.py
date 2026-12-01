"""Review concrete remaining address conversions in the current generated product."""
import json
import re
from pathlib import Path
from campaigns.recipes import helper


def review(ctx, compiled, document, label):
    audit = helper(ctx.root/'tests/Audit/audit_product.py')
    files = helper(Path(__file__).with_name('current_evidence.py'))
    name = 'GeneratedAddressAudit'
    project = ctx.root/('NativeOracle/'+name)/(name+'.csproj')
    tool = ctx.work/'generated-address-tool'/(name+'.dll')
    if not tool.exists():
        ctx.run(['dotnet','build',project,'-c','Release','--artifacts-path',ctx.work/'generated-address-products',
                 '-o',tool.parent], 'generated-address-tool-build',timeout=600)
    analysis_path = ctx.artifacts/(label+'-addresses.json')
    ctx.run(['dotnet',tool,compiled['inventory'],compiled['assembly'],analysis_path],label+'-addresses',timeout=600)
    data = json.loads(analysis_path.read_text())
    owner = files.OWNER+'+Libc'
    limits = {'PinAndRoot':{'GlobalArrayZeroed','GlobalArrayFrom','GlobalAlignedZeroed'},'L':set()}
    for name, allowed in limits.items():
        edges = [e for e in document['calls'] if e['target_type']==owner and e['target_method']==name]
        audit.require({(e['caller_type'],e['caller_method']) for e in edges} == {(owner,n) for n in allowed},
                      'Unreviewed lifetime caller of '+name)
    methods = {(m['type'],m['name']):m for m in document['methods']}
    buckets = {t+'/.cctor':('Storage','GetArrayDataReference','The readonly static array roots the pinned pool for the type lifetime.')
               for t in (files.OWNER+'.CPythonLiterals',files.OWNER+'.Libc.LiteralPool',files.OWNER+'.Libc.ProtocolDatabase')}
    for n in ('L16','L32','PinAndRoot'):
        reason = ('The literal dictionary publishes the pointer and the shared root list retains the winning pinned array.' if n != 'PinAndRoot'
                  else 'Each calling allocator supplies a pinned array. The managed root list retains it before conversion.')
        buckets[files.OWNER+'.Libc/'+n] = ('arr','GetArrayDataReference',reason)
    for var in ('u8','data'):
        buckets[files.OWNER+'.Libc/L-'+var] = (var,'GetReference','The compiled product has no calls to this span conversion overload.')
    exceptions, seen = [], set()
    for row in data['remaining_address_conversions']:
        name = row['region'].split(':')[1]
        args = [r for r in row['bound_references'] if r['expression'] in ('Storage','arr','u8','data')]
        audit.require(len(args)==1,'Unknown owner of remaining address conversion')
        ref = args[0]
        scope = ref['facts']['containing_type'].removeprefix('global::')
        key = scope+'/'+name+('-'+ref['expression'] if name=='L' else '')
        audit.require(key in buckets and key not in seen,'Unexpected/duplicate lifetime conversion '+key)
        seen.add(key)
        var,func,reason = buckets[key]
        audit.require(row['expression'] == f'Unsafe.AsPointer(ref MemoryMarshal.{func}({var}))'
                      and row['bound_symbol']['containing_type']=='global::System.Runtime.InteropServices.MemoryMarshal',
                      'Unexpected storage conversion in '+key)
        method_owner = files.OWNER+scope[len(files.OWNER):].replace('.','+')
        m = methods[method_owner,name]
        calls = {s['target_method'] for s in m['call_sites']}
        fields = {(s['target_field'],s['opcode']) for s in m['field_sites']}
        text = Path(row['path']).read_bytes().decode('utf-8-sig').encode('utf-16-le')
        start = int(row['region'].rsplit(':',1)[1])
        segment = text[2*start:2*(row['span_start']+row['span_length']+300)].decode('utf-16-le')
        if name=='.cctor':
            audit.require(re.search(r'Storage\s*=\s*GC\.AllocateUninitializedArray<byte>\([^;]+,\s*pinned:\s*true\);',segment)
                          and {'AllocateUninitializedArray','GetArrayDataReference','AsPointer'} <= calls
                          and {('Storage','stsfld'),('Storage','ldsfld'),('Pointer','stsfld')} <= fields
                          and any(f['type']==method_owner and f['name']=='Storage' and f['attributes']&48==48
                                  for f in document['fields']), 'Unpinned or unrooted generated pool '+scope)
        if name in ('L16','L32'):
            scalar = 'char' if name=='L16' else 'uint'
            audit.require(re.search(r'GC\.AllocateUninitializedArray<'+scalar+r'>\([^;]+,\s*pinned:\s*true\)',segment)
                          and 'if (actual == ptr)' in segment and '_globalArrayRoots.Add(arr)' in segment
                          and {'AllocateUninitializedArray','GetOrAdd','Add','AsPointer'} <= calls
                          and ('_globalArrayRoots','ldsfld') in fields,'Literal pointer lifetime differs')
        if name=='PinAndRoot':
            audit.require('roots.Add(arr)' in segment and ('_globalArrayRoots','ldsfld') in fields and 'Add' in calls,
                          'Global pinned storage lost its managed root')
            for caller in limits[name]:
                m = methods[owner,caller]
                audit.require(any(s['target_type']=='System.GC' and s['target_method'] in ('AllocateArray','AllocateUninitializedArray')
                                  for s in m['call_sites']), 'Unreviewed allocation in '+caller)
            body = Path(row['path']).read_text()
            for expression in ('PinAndRoot(GC.AllocateArray<T>(length, pinned: true))',
                               'GC.AllocateUninitializedArray<T>(init.Length, pinned: true)',
                               'GC.AllocateArray<byte>(checked(sizeof(T) * length + alignment - 1), pinned: true)'):
                audit.require(expression in body,'Missing pinned allocation '+expression)
        exceptions.append({**{k:row[k] for k in ('path','span_start','span_length','expression')},
                           'source_sha256':data['source_files'][row['path']], 'category':'runtime-owner','reason':reason})
    audit.require(seen==buckets.keys(),'Incomplete lifetime conversion inventory')
    form = compiled['identity']['form']
    sources = [{**files.item(project.parent/path),'resource':resource} for path,resource in
               [('Program.cs','GeneratedAddressAudit.Program.cs'),(project.name,'GeneratedAddressAudit.Project')]]
    observation = dict(source_files=data['source_files'],analysis=files.item(analysis_path),
                       unresolved_pure_sites=data['unresolved_pure_sites'],exceptions=exceptions,analyzer_sources=sources)
    receipt = Path(compiled['identity']['receipt'])
    return files.save(ctx.artifacts/(label+'-address-review.json'),
        dict(receipt=json.loads(receipt.read_text())['run_id'],receipt_sha256=audit.digest(receipt),
             status='qualified',forms={form:observation}))
