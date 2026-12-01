"""Build the same-input allocation, semantic and address evidence for a new publication."""
import hashlib
import json
from pathlib import Path

from campaigns.recipes import helper

OWNER = 'Managed.Interpreters.CPython'


def item(path):
    path = Path(path).resolve()
    return {'path':str(path), 'sha256':hashlib.sha256(path.read_bytes()).hexdigest()}


def save(path, data):
    path.write_text(json.dumps(data, indent=2)+'\n')
    return item(path)


def shared_controls(ctx):
    if '_cpython_semantic_controls' in vars(ctx):
        return ctx._cpython_semantic_controls
    work = ctx.work/'generated-data-controls'
    work.mkdir(parents=True, exist_ok=True)
    fixtures = ctx.repo/'DotCC.FunctionalTests/Fixtures'
    sources, transcripts, commands = [], [], []
    def run(argv, label):
        ctx.run(argv, label, timeout=1200)
        record = ctx.receipt['commands'][-1]
        log = item(record['stdout'])
        saved = save(work/(label+'.json'), {'argv':record['command'], 'log':log['path'], 'exit':record['exit_code']})
        commands.append({**saved, 'log_sha256':log['sha256']})
        return log
    for name in ('scoped-global-addresses', 'constant-byte-payloads'):
        source = fixtures/name/'main.c'
        expected = item(fixtures/name/'expected-stdout.txt')
        sources.append(item(source))
        run(['cc', '-std=gnu11', source, '-o', work/name], name+'-native-build')
        log = run([work/name], name+'-native-run')
        transcripts.append(dict(log=log['path'], log_sha256=log['sha256'], expected=expected['path'], expected_sha256=expected['sha256']))
    project = ctx.repo/'DotCC.FunctionalTests/DotCC.FunctionalTests.csproj'
    sources.extend(item(project.parent/name) for name in ('DeclaratorInitializerExecutionTests.cs','ManagedLibraryTests.AddressReuse.cs'))
    expression = ('(DisplayName~scoped-global-addresses|DisplayName~constant-byte-payloads|'
                  'FullyQualifiedName~Cached_global_addresses_track_GC_and_rebind_after_owner_changing_calls)'
                  '&FullyQualifiedName!~MsvcOracleTests&FullyQualifiedName!~GccWslOracleTests')
    run(['dotnet','test',project,'-c','Release','--filter',expression,'--logger','trx;LogFileName=semantics.trx',
         '--results-directory',work], 'address-and-payload-semantic-tests')
    semantics = dict(categories=['changing-base','side-effects','branches','volatile-atomic-tls','alias-writes',
                                 'gc-owner-lifetime','exact-bytes-terminators','writable-identity-alignment',
                                 'initialization-order','native','direct','object'],
                     native_transcripts=transcripts, commands=commands, inputs=sources, test_results=[item(work/'semantics.trx')])
    native = helper(ctx.root/'scripts/native.py')
    build, staged = native.ensure(ctx)
    source = ctx.root/'NativeOracle/GeneratedDataAudit/product_tables.c'
    archive = build/'libpython3.13.a'
    ctx.run(['cc',source,archive,build/'Modules/_hacl/libHacl_Hash_SHA2.a','-lm','-ldl','-lpthread','-o',work/'tables'],
            'generated-native-tables-build')
    ctx.run([work/'tables'], 'generated-native-tables-run')
    oracle = dict(source=item(source), archive=item(archive), transcript=item(ctx.artifacts/'generated-native-tables-run.log'),
                  actualSourceBytes=[dict(original=item(ctx.sources['product']/name),actualNativeSource=item(staged/name))
                      for name in ('Objects/longobject.c','Python/pyctype.c','Objects/unicodectype.c','Objects/unicodetype_db.h')])
    result = semantics, oracle
    ctx._cpython_semantic_controls = result
    return result


def binding(project, pe, products):
    profile = helper(Path(__file__).with_name('actual_profile_input.py'))
    identity = helper(Path(__file__).with_name('pe_identity.py'))
    maps, sources = profile.project_sources(project, products)
    return dict(pe=identity.pe_identity(pe), pdb=item(pe.with_suffix('.pdb')), project=item(project),
                products=str(products) if products else None, pathMap=[list(m) for m in maps],
                compileInputs={str(s):item(s)['sha256'] for s in sorted(sources)})


def typed_probe(ctx, compiled, products, label, oracle):
    base = ctx.work/label
    project, pe = Path(compiled['identity']['project']), Path(compiled['assembly'])
    inventory = Path(compiled['inventory'])
    generator = helper(ctx.root/'scripts/generated_code_evidence.py')
    generator._typed_probe(json.loads(inventory.read_text()), inventory, base, project, pe, OWNER, None)
    entry = base/'AllocationProbe.csproj'
    identity = helper(Path(__file__).with_name('pe_identity.py')).pe_identity
    proof = dict(schemaVersion=2, product=identity(pe), inventory=item(inventory),
                 probeInputs=item(base/'probe-inputs.json'), nativeOracle=oracle)
    for mode in ('jit','aot'):
        output = base/mode
        target = base/(mode+'-products')
        args = ['-r',ctx.options.rid,'-p:PublishAot=true'] if mode == 'aot' else []
        ctx.run(['dotnet','publish' if mode=='aot' else 'build',entry,'-c','Release','--artifacts-path',target,
                 '--disable-build-servers','-m:1','-o',output,*args], label+'-'+mode+'-build', timeout=1800)
        executable = output/('AllocationProbe' if mode=='aot' else 'AllocationProbe.dll')
        report = base/(mode+'.json')
        argv = ([] if mode=='aot' else ['dotnet'])+[executable,report,oracle['transcript']['path']]
        ctx.run(argv,label+'-'+mode+'-run',timeout=900,separate=True)
        run = ctx.receipt['commands'][-1]
        result = item(report)
        binary = item(executable)
        record = save(base/(mode+'-execution.json'),dict(argv=run['command'],exitCode=run['exit_code'],status=run['status'],
            timedOut=run.get('timed_out',False),stdout=item(run['stdout']),stderr=item(run['stderr']),
            reportSha256=result['sha256'],executableSha256=binary['sha256']))
        cell = dict(report=result, execution=record, executable=binary, productBinding=binding(project,pe,products))
        if mode=='jit':
            selected = output/'TranslatedCPython.dll'
            actual = executable
        else:
            response, = target.rglob('AllocationProbe.ilc.rsp')
            lines = response.read_text().splitlines()
            def resolve(path):
                return (entry.parent/path.strip('"')).resolve()
            refs = [resolve(s[3:]) for s in lines if s.startswith('-r:')]
            selected, = (r for r in refs if r.name=='TranslatedCPython.dll')
            actual, = [resolve(s) for s in lines if s and not s.startswith('-')]
            obj, = [resolve(s[3:]) for s in lines if s.startswith('-o:')]
            cell.update(response=item(response),responseProjectDirectory=str(entry.parent),nativeObject=item(obj),
                        selectedReferences=[identity(r) for r in refs],roots=[s for s in lines if s.startswith('--root:')])
        cell.update(entry=binding(entry,actual,target), productReference=identity(selected))
        proof[mode] = cell
    return save(base/'typed-proof.json', proof)


def build(ctx, compiled, document, products, label):
    key = (compiled['identity']['receipt_sha256'], compiled['identity']['form'], compiled['assembly_sha256'])
    cache = vars(ctx).setdefault('_cpython_current_data', {})
    if key not in cache:
        semantics, oracle = shared_controls(ctx)
        typed = typed_probe(ctx, compiled, products, label+'-probe', oracle)
        address = helper(Path(__file__).with_name('current_addresses.py')).review(ctx, compiled, document, label)
        inventory = json.loads(Path(compiled['inventory']).read_text())
        cache[key] = dict(receipt_sha256=key[0],source_files={r['path']:r['sha256'] for r in inventory['files']},
                          typed_data=typed, semantics=semantics, address_review=address)
    return cache[key]


def completed(ctx, selected, actual_proof, label):
    """Prepare an index for the existing strict completed-cell acceptance reader."""
    delivery = helper(ctx.root/'tests/Delivery/campaign_hooks.py')
    actual = json.loads(Path(actual_proof['path']).read_text())
    if item(actual_proof['path'])['sha256'] != actual_proof['sha256']:
        raise RuntimeError('Actual upstream compilation input changed')
    library = actual['library']
    pe = Path(library['identity']['path'])
    document = delivery.inspect(ctx, delivery.metadata_tools(ctx), pe, label+'-product')
    compiled = delivery.inspect_generated_data(ctx, selected, document, label)
    evidence = build(ctx, compiled, document, library['products'], label)
    return save(ctx.artifacts/(label+'-evidence.json'),dict(evidence,
                compiled_proof=save(ctx.artifacts/(label+'-compiled.json'),compiled),
                actual_metadata=item(ctx.artifacts/(label+'-product.metadata.json')),
                inventory=item(compiled['inventory']),compiled_il=item(compiled['il_report'])))
