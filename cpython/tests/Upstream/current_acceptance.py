"""Qualify actual current upstream execution with fresh same-pin native witnesses."""
from collections import Counter, defaultdict
import json
from pathlib import Path

from campaigns.recipes import helper


_archived = helper(Path(__file__).resolve().parents[1] / 'ActualQualificationR40/acceptance.py')
EXACT_IDS, TWO_MODE_IDS = _archived.EXACT_IDS, _archived.TWO_MODE_IDS
digest, require = _archived.digest, _archived.require
load_coverage, validate_coverage = _archived.load_coverage, _archived.validate_coverage


def validate_exception_policy(policy, inventory):
    rows = policy['exceptions']
    require(policy['scope'] == 'CPython frozen upstream cases only' and policy['explicitUserAuthorization'], 'Wrong policy scope/authority')
    require(len(rows) == 5 and {r['case'] for r in rows} == EXACT_IDS, 'Wrong authorized exception IDs')
    require(Counter(r['status'] for r in rows) == {'required-skip': 2, 'required-expected-failure': 3}, 'Wrong exception statuses')
    require(inventory['status'] == 'frozen' and len(inventory['required_cases']) == 4867, 'Wrong frozen inventory')
    require(EXACT_IDS <= set(inventory['required_cases']), 'Exception outside frozen inventory')
    return rows


def assess_outcomes(report, inventory, policy, source_hashes):
    require(report['implementation'] == 'translated' and report['scope'] == 'selected-upstream-cases', 'Not full translated execution')
    require(report['selected_case_ids'] == inventory['required_cases'], 'Changed/subset selection')
    require(len(report['discovery']) == 23 and all(g['status'] == 'discovered' for g in report['discovery']), 'Incomplete discovery')
    discovered = [case for group in report['discovery'] for case in group['cases']]
    require(len(discovered) == len(set(discovered)) and set(discovered) == set(inventory['discovered_cases']), 'Changed discovery IDs')
    require(set(report.get('helper_origins', {})) == set(inventory['required_helper_modules'])
            and set(report['helper_origins'].values()) == {'built-in'}, 'Wrong static helper closure/origin')
    details = {r['case']: r for group in report['discovery'] for r in group['case_details']}
    exceptions = {r['case']: r for r in policy['exceptions']}
    for case, exception in exceptions.items():
        require(case in details, 'Missing exception source detail')
        detail = details[case]
        require(source_hashes.get(case) == exception['sourceSha256'], 'Actual exception source bytes differ')
        require(detail['source'] == exception['methodSource'] and detail['method'] == exception['method']
                and detail['declaring_class'] == exception['declaringClass']
                and detail['expected_failure'] == exception['expectedFailure'], 'Actual method/decorator/source differs')
    outcomes = defaultdict(list)
    for row in report['cases']:
        outcomes[row['case']].append(row)
    required = set(inventory['required_cases'])
    blockers = []
    missing = sorted(required - outcomes.keys())
    for case in sorted(outcomes.keys() - required):
        blockers.append({'case': case, 'status': 'unexpected-id'})
    for case in sorted(required & outcomes.keys()):
        for row in outcomes[case]:
            if case in exceptions:
                exception = exceptions[case]
                if row['status'] != exception['status'] or row.get('reason') != exception.get('reason'):
                    blockers.append({'case': case, 'status': row['status'], 'reason': 'Authorized native status/reason changed'})
            elif row['status'] != 'passed':
                blockers.append(row)
    blockers.extend({'case': case, 'status': 'unrun-or-fatal'} for case in missing)
    require(not report.get('failure'), 'Interrupted/fatal runner report')
    accepted = [outcomes[case][0] for case in sorted(EXACT_IDS) if case in outcomes
                and all(row['status'] == exceptions[case]['status'] and row.get('reason') == exceptions[case].get('reason')
                        for row in outcomes[case])]
    return {'acceptance': 'accepted-with-five-explicit-native-parity-exceptions' if not blockers and len(accepted) == 5 else 'blocked',
        'rawOutcomeEvents': dict(Counter(row['status'] for row in report['cases'])),
        'acceptedExceptionCount': len(accepted), 'acceptedExceptions': accepted,
        'blockingOutcomes': blockers, 'rawRunnerStatus': report['status'],
        'rawQualifiesTranslatedInterpreter': report['qualifies_translated_interpreter'],
        'scope': 'This CPython upstream acceptance decision does not close other campaign gates or waive DotCC CI.'}


def evaluation_inputs(report_path, journal_path, actual_proof_path, execution_proof_path, commands_path, inventory):
    def read(path):
        return json.loads(Path(path).read_text())
    report = read(report_path)
    rows = [json.loads(line) for line in Path(journal_path).read_text().splitlines()]
    outcomes = [r for r in rows if r['status'] != 'started']
    require(outcomes == report['cases'], 'Raw report differs from durable case journal')
    started = Counter(r['case'] for r in rows if r['status'] == 'started')
    completed = Counter(r['case'] for r in outcomes)
    require(started == completed and set(started) == set(inventory['required_cases']), 'Unrun/fatal/extra journal IDs or occurrences')
    expected_occurrences = Counter(inventory['required_cases'])
    for group in report['discovery']:
        for case, count in group['duplicate_loader_occurrences'].items():
            if case in expected_occurrences:
                expected_occurrences[case] += count - 1
    require(started == expected_occurrences, 'Changed upstream loader occurrence counts')
    for status, count in Counter(r['status'] for r in outcomes).items():
        require(report['counts'][status] == count, 'Raw report counts differ')
    proof = read(actual_proof_path)
    execution = read(execution_proof_path)
    entry = execution.get('entry', proof['entry'])
    entry = entry.get('identity', entry)
    require(digest(entry['path']) == entry['sha256'], 'Actual entry bytes changed')
    library = proof['library']['identity']
    facade = proof['facade']['identity']
    require(all(digest(ref['path']) == ref['sha256'] for ref in (library, facade)), 'Actual product/facade bytes changed')
    refs = execution.get('references', proof['references'])
    for selected in (library, facade):
        require(any(Path(ref['path']).name == Path(selected['path']).name and ref['sha256'] == selected['sha256']
                    and digest(ref['path']) == ref['sha256'] for ref in refs), 'Wrong execution library/facade')
    matching = [r for r in read(commands_path) if entry['path'] in r['command'] and str(Path(report_path).resolve()) in r['command']]
    require(len(matching) == 1 and matching[0]['status'] in ('passed', 'failed') and matching[0]['exit_code'] in (0, 1), 'No matching completed actual command')
    return report, library, entry, matching[0]


def reference(path):
    return {'path': str(Path(path).resolve()), 'sha256': digest(path)}


def integrate_coverage(result, report, source_hashes, coverage, actual_library):
    if coverage is None:
        result['complementaryAssertionCoverage'] = []
        return result
    validate_coverage(coverage, source_hashes, actual_library)
    recognized_reasons = {
        'test.test_codecs.LocaleCodecTest.test_decode_surrogatepass': "'utf-8' decoder doesn't support surrogatepass error handler",
        'test.test_codecs.LocaleCodecTest.test_encode_surrogatepass': "'utf-8' encoder doesn't support surrogatepass error handler",
    }
    covered = []
    blockers = []
    for row in result['blockingOutcomes']:
        if row['case'] in TWO_MODE_IDS and row['status'] == 'required-skip' and row.get('reason') == recognized_reasons[row['case']]:
            covered.append(row)
        else:
            blockers.append(row)
    config = report['interpreter_configuration']
    startup = (config['utf8_mode'] == 0 and config['isolated'] == config['ignore_environment'] == 1
               and config['filesystem_encoding'] == 'utf-8')
    if not startup:
        blockers.append({'case': '<primary-startup>', 'status': 'wrong-startup',
            'reason': 'Primary full execution requires native-faithful preinit C.UTF-8 with Utf8Mode=false'})
    result['blockingOutcomes'] = blockers
    result['complementaryAssertionCoverage'] = covered
    result['primaryStartupQualified'] = startup
    result['acceptance'] = ('accepted-with-five-exceptions-and-two-configuration-witnesses'
        if not blockers and len(result['acceptedExceptions']) == 5 else 'blocked')
    result['configurationCoverageDoesNotRelabelRawSkips'] = True
    return result


def validate_current_native(policy, inventory, policy_path, inventory_path, native_path, commands):
    rows = validate_exception_policy(policy, inventory)
    native = json.loads(Path(native_path).read_text())
    require(native['status'] == 'passed' and native['scope'] == 'exact five native exception witnesses in mode 0',
            'Wrong current native witness scope/status')
    require(native['inventory'] == reference(inventory_path) and native['policy'] == reference(policy_path)
            and native['source_revision'] == inventory['source_revision'], 'Current native pin or policy differs')
    interpreter = native['interpreter']
    require(interpreter['version'].split()[0] == inventory['python_version']
            and interpreter['utf8_mode'] == 0 and interpreter['isolated'] == interpreter['ignore_environment'] == 1
            and interpreter['locale'] == 'C.UTF-8' and interpreter['filesystem_encoding'] == 'utf-8',
            'Wrong current native interpreter configuration')
    binary = native['executable']
    require(reference(binary['path']) == binary and any(
        binary['path'] in record['command'] and str(Path(native_path).resolve()) in record['command']
        and record['status'] == 'passed' and record['exit_code'] == 0 for record in commands),
        'Missing matching current native execution')
    journal = native['journal']
    require(reference(journal['path']) == journal, 'Current native exception journal changed')
    events = [json.loads(line) for line in Path(journal['path']).read_text().splitlines()]
    started = Counter(row['case'] for row in events if row['status'] == 'started')
    completed = [row for row in events if row['status'] != 'started']
    require(started == Counter(EXACT_IDS) == Counter(row['case'] for row in completed),
            'Current native exception occurrences differ')
    witnesses = {row['case']: row['nativeModeWitnesses']['0'] for row in native['witnesses']}
    require(len(native['witnesses']) == len(witnesses) == 5 and set(witnesses) == EXACT_IDS,
            'Incomplete current native exception closure')
    for row in rows:
        witness = witnesses[row['case']]
        source = witness['originalSource']
        require(witness['availability'] == 'executed exact unchanged case'
                and reference(source['path']) == source and source['sha256'] == row['sourceSha256'],
                'Wrong current native exception source witness')
        outcomes = [event for event in completed if event['case'] == row['case']]
        require(outcomes == witness['outcomes'] and outcomes[0]['status'] == row['status']
                and outcomes[0].get('reason') == row.get('reason'), 'Wrong current native exception status or reason')
        if row['expectedFailure']:
            require(bool(outcomes[0].get('traceback')), 'Missing current native expected-failure traceback')


def evaluate_current(report_path, journal_path, actual_proof_path, execution_proof_path, commands_path,
                     policy_path, inventory_path, coverage_manifest, native_exceptions):
    policy = json.loads(Path(policy_path).read_text())
    require(digest(inventory_path) == policy['inputs']['inventory']['sha256'], 'Frozen inventory changed')
    inventory = json.loads(Path(inventory_path).read_text())
    commands = json.loads(Path(commands_path).read_text())
    validate_current_native(policy, inventory, policy_path, inventory_path, native_exceptions, commands)
    report, library, entry, command = evaluation_inputs(
        report_path, journal_path, actual_proof_path, execution_proof_path, commands_path, inventory)
    require(report['inventory'] == str(Path(inventory_path).resolve())
            and command['exit_code'] == 1 and command['status'] == 'failed'
            and report['status'] == 'blocked-or-failed' and not report['qualifies_translated_interpreter'],
            'Current primary runner status or inventory differs')
    details = {row['case']: row for group in report['discovery'] for row in group['case_details']}
    hashes = {case: digest(details[case]['upstream_path']) for case in EXACT_IDS | TWO_MODE_IDS}
    coverage = load_coverage(coverage_manifest, library)
    result = integrate_coverage(assess_outcomes(report, inventory, policy, hashes), report, hashes, coverage, library)
    result['bindings'] = {name: reference(path) for name, path in (
        ('rawReport', report_path), ('rawJournal', journal_path), ('actualProductProof', actual_proof_path),
        ('executionProof', execution_proof_path), ('commands', commands_path), ('exceptionPolicy', policy_path),
        ('frozenInventory', inventory_path), ('nativeExceptions', native_exceptions),
        ('configurationCoverage', coverage_manifest))}
    result['actualLibrary'] = library
    result['actualEntry'] = entry
    return result
