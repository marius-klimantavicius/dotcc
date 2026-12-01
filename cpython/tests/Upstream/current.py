"""Reproduce the ordinary upstream matrix and its matching current evidence."""
from dataclasses import replace
import json
from pathlib import Path
import shutil

from campaigns.identity import HashPolicy, write_json
from campaigns.inputs import acquire
from campaigns.recipes import helper


PROFILE = 'upstream-tests-static'


def save(path, data, gate):
    write_json(path, data)
    return gate.reference(path)


def environment(work, *, utf8=1):
    return dict(LC_ALL='C.UTF-8', LANG='C.UTF-8', PYTHONUTF8=str(utf8),
                PYTHONHOME=str(work/'ignored-poison'), PYTHONPATH=str(work/'ignored-poison'))


def native_control(ctx, gate):
    base = ctx.work/'upstream-native'
    build = base/'build'
    build.mkdir(parents=True)
    source = acquire(replace(next(ctx.recipe.sources(ctx.root)), directory=base/'source'),
                     HashPolicy('strict'), ctx.options.fetch)
    env = dict(LC_ALL='C.UTF-8', LANG='C.UTF-8', CPPFLAGS='-D_Py_FORCE_UTF8_LOCALE=1')
    ctx.run(['bash',source/'configure','--disable-shared','--without-ensurepip',
             '--without-mimalloc','--with-computed-gotos=no'], 'upstream-native-configure', cwd=build, env=env)
    ctx.run(['make','-j2','all','libpython3.13.a'], 'upstream-native-build', cwd=build, env=env, timeout=1800)
    exceptions = ctx.artifacts/'upstream-native-exceptions.json'
    ctx.run([build/'python','-I','-B','-X','utf8=0',ctx.root/'tests/Upstream/native_exceptions.py',
             '--source',source,'--output',exceptions], 'upstream-native-exceptions', cwd=base, env=env)
    archive = build/'libpython3.13.a'
    control = base/'complementary-host'
    host = ctx.root/'src/Host/dotcc_cpython_host.c'
    control_source = ctx.root/'tests/TargetLocalePolicyR42/native_control.c'
    ctx.run(['cc','-std=c11','-O2',env['CPPFLAGS'],'-Wl,--export-dynamic',
             '-Wl,-u,_PyInterpreterConfig_InitFromDict','-I',build,'-I',source/'Include','-I',host.parent,
             control_source,host,archive,'-lm','-ldl','-lpthread','-o',control],
            'upstream-native-complementary-build', cwd=base, env=env)
    stdlib = base/'stdlib'
    shutil.copytree(source/'Lib',stdlib,ignore=shutil.ignore_patterns('__pycache__','*.pyc'))
    dynload = build/(build/'pybuilddir.txt').read_text().strip()
    shutil.copytree(dynload,stdlib/'lib-dynload')
    return dict(exceptions=gate.reference(exceptions), control=control, stdlib=stdlib,
                inputs=[gate.reference(path) for path in (control,control_source,host,archive,*sorted(dynload.glob('*.so')))])


def build(ctx, delivery, project, base, mode, label, *properties):
    output, products = base/'app', base/'products'
    aot = ['-r',ctx.options.rid,'-p:PublishAot=true','-p:StripSymbols=true'] if mode == 'aot' else []
    delivery.managed(ctx,'publish' if aot else 'build',project,label,*properties,
                     '--artifacts-path',products,'--disable-build-servers','-m:1','-o',output,*aot)
    return output, products


def compilation_paths(ctx, project, output, products, mode, gate):
    identity = helper(ctx.root/'tests/Audit/pe_identity.py').pe_identity
    assembly = project.stem
    if mode == 'jit':
        entry = output/(assembly+'.dll')
        return entry, entry, sorted(output.glob('*.dll')), None
    response, = products.rglob(assembly+'.ilc.rsp')
    lines = response.read_text().splitlines()

    def resolve(path):
        return (project.parent/path.strip('"')).resolve()

    entry, = [resolve(line) for line in lines if line and not line.startswith('-')]
    obj, = [resolve(line[3:]) for line in lines if line.startswith('-o:')]
    references = [resolve(line[3:]) for line in lines if line.startswith('-r:')]
    if len(references) != len(set(references)):
        raise RuntimeError('Duplicate upstream ILC input')
    executable = output/assembly
    return entry, executable, references, dict(
        response=gate.reference(response), entry=gate.reference(entry), executable=gate.reference(executable),
        objects=[gate.reference(obj)], references=[identity(path) for path in references],
        roots=[line for line in lines if line.startswith('--root:')])


def role(ctx, pe, project, products):
    sources = helper(ctx.root/'tests/Audit/actual_profile_input.py')
    identity = helper(ctx.root/'tests/Audit/pe_identity.py').pe_identity
    maps, _ = sources.project_sources(project, products)
    bound = sources.bind(ctx.root, pe, project, ctx.root/'tests/Audit/pdb_sources.py', products)
    if not bound['documents']:
        raise RuntimeError('Upstream actual PE has no bound source documents')
    return dict(identity=identity(pe),sourceBinding=bound,pathMap=[list(mapping) for mapping in maps],products=str(products))


def actual_inputs(ctx, project, product, output, products, form, mode, gate):
    entry, executable, refs, ilc = compilation_paths(ctx, project, output, products, mode, gate)
    library, = [path for path in refs if path.name == 'TranslatedCPython.dll']
    facade, = [path for path in refs if path.name == 'Managed.CPython.dll']
    return dict(profile=PROFILE, form=form, mode=mode, ILC=ilc, executable=gate.reference(executable),
                references=[gate.reference(path) for path in refs], entry=role(ctx,entry,project,products),
                library=role(ctx,library,product,products),
                facade=role(ctx,facade,ctx.root/'src/Managed.CPython/Managed.CPython.csproj',products))


def complementary(ctx, base, inventory, primary, proof, native, delivery, gate, label):
    mode = proof['mode']
    selected = base/'actual-references'
    selected.mkdir(parents=True)
    for role_name in ('library','facade'):
        shutil.copy2(proof[role_name]['identity']['path'],selected)
    r40 = ctx.root/'tests/ActualQualificationR40'
    project = (r40/'ComplementaryR40.csproj' if mode == 'jit'
               else ctx.root/'tests/FinalMatrixR41/ComplementaryAotR41.csproj')
    output, products = build(ctx, delivery, project, base, mode, label+'-build',
                             f'-p:ActualInputDirectory={selected}')
    entry, executable, refs, ilc = compilation_paths(ctx, project, output, products, mode, gate)
    for role_name in ('library','facade'):
        original = proof[role_name]['identity']
        byte_match, = [path for path in refs if path.name == Path(original['path']).name]
        if gate.digest(byte_match) != original['sha256']:
            raise RuntimeError('Complementary upstream entry selects another actual '+role_name)
    input_proof = save(base/'input-proof.json',
        dict(entry=gate.reference(executable), sourceBinding=role(ctx,entry,project,products)['sourceBinding'],
             references=[gate.reference(path) for path in refs],ILC=ilc),gate)
    details = {row['case']:row for group in primary['discovery'] for row in group['case_details']}
    ids = sorted(gate.TWO_MODE_IDS)
    inputs = dict(cases=[dict(case=case,detail=details[case],sourceSha256=gate.digest(details[case]['upstream_path']))
                         for case in ids])
    results = {}
    for name in ('actual','native'):
        payload = base/name
        stdlib = payload/'stdlib'
        origin = Path(proof['executable']['path']).parent/'cpython/stdlib' if name == 'actual' else native['stdlib']
        shutil.copytree(origin,stdlib,ignore=shutil.ignore_patterns('__pycache__','*.pyc'))
        app = payload/'app'
        app.mkdir()
        shutil.copy2(r40/'complementary_probe.py',app/'locale_probe.py')
        shutil.copy2(ctx.root/'tests/Upstream/run_inventory.py',app/'run_inventory.py')
        save(app/'locale-probe-inputs.json',inputs,gate)
        report = base/(name+'-two.json')
        if name == 'actual':
            command = delivery.command(output,project.stem,mode)
            arguments = [*command,'legacy','selected','probe',stdlib,app,inventory,report]
        else:
            arguments = [native['control'],stdlib,app,report,'1','C.UTF-8']
        ctx.run(arguments,label+'-'+name,timeout=300,cwd=payload,env=environment(payload,utf8=0))
        results[name] = gate.reference(report)
    commands = save(base/'commands.json',ctx.receipt['commands'],gate)
    result = save(base/'coverage-result.json',
        dict(**results, actualInput=input_proof, nativeInputs=native['inputs'], commands=commands),gate)
    return save(base/'two-mode-coverage.json',
        dict(scope='exact two supported startup configurations',caseIds=ids,result=result),gate)


def run(ctx, suite, products, selected_modes, profile_audit, retain_report, reviewed_acceptance):
    gate = helper(ctx.root/'tests/Upstream/current_acceptance.py')
    delivery = helper(ctx.root/'tests/Delivery/campaign_hooks.py')
    evidence = helper(ctx.root/'tests/Audit/current_evidence.py')
    receipt = json.loads((ctx.root/'artifacts/campaign/current-upstream-tests-static.json').read_text())['receipt']
    inventory = ctx.root/'tests/Upstream/inventory.frozen.json'
    project = ctx.root/'tests/Upstream/Upstream.csproj'
    native = native_control(ctx,gate)
    failed = []
    for form, product in products.items():
        selected = profile_audit.identity(ctx.root,form,product,receipt)
        for mode in selected_modes:
            label = 'upstream-'+form+'-'+mode
            cell = dict(profile=PROFILE,form=form,mode=mode,product=str(product),status='unrun',
                        translation_identity=selected)
            ctx.receipt.setdefault('upstream_cells',[]).append(cell)
            try:
                base = ctx.work/label
                output, build_products = build(ctx,delivery,project,base,mode,label+'-build',f'-p:CPythonProject={product}')
                proof = actual_inputs(ctx,project,product,output,build_products,form,mode,gate)
                report = ctx.artifacts/(label+'.json')
                command = delivery.command(output,'Upstream',mode)
                ctx.run([*command,output/'cpython/stdlib',inventory,report,'qualify'],label+'-run',
                        timeout=suite.timeout,cwd=base,check=False,separate=True,env=environment(base))
                raw_result = ctx.receipt['commands'][-1]
                cell.update(raw_runner_exit=raw_result['exit_code'],raw_runner_command_status=raw_result['status'])
                primary = retain_report(cell,report)
                if not primary or primary['required_unexecuted'] or raw_result['exit_code'] != 1:
                    raise RuntimeError('Incomplete ordinary upstream execution')
                coverage = complementary(ctx,base/'complementary',inventory,primary,proof,native,delivery,gate,label+'-mode1')
                actual = save(ctx.artifacts/(label+'-actual-inputs.json'),proof,gate)
                completed = evidence.completed(ctx,selected,actual,label+'-actual')
                review = profile_audit.completed_compilation_review(ctx.root,selected,actual,completed)
                cell['compiled_review'] = review
                execution = save(base/'execution-input.json',
                    dict(entry=proof['executable'],references=proof['references'],ILC=proof['ILC']),gate)
                artifacts = dict(rawReport=gate.reference(report),rawJournal=gate.reference(report.with_suffix('.journal.jsonl')),
                    actualInputProof=actual,executionProof=execution,commands=save(base/'commands.json',ctx.receipt['commands'],gate),
                    configurationCoverage=coverage,nativeExceptions=native['exceptions'])
                reviewed_acceptance(ctx,cell,artifacts,review,label)
                if profile_audit.identity(ctx.root,form,product,receipt) != selected:
                    raise RuntimeError('Test-profile publication changed during upstream execution')
                cell['status'] = 'accepted'
            except Exception as error:
                cell.update(status='blocked-or-failed',error=str(error))
                failed.append(label)
            finally:
                ctx.save()
    if failed:
        raise RuntimeError('Required translated upstream cells failed/blocked: '+', '.join(failed))
