// Use the runner's event stream, never the text printed by a test fixture.
export default async function* summarize(events) {
  let passed = 0;
  for await (const {type, data} of events) {
    // Node marks a module with no test cases as a successful file wrapper.
    const fileWrapper = data.nesting === 0 && data.name === data.file &&
      data.line === 1 && data.column === 1;
    if (type === 'test:pass' && data.details?.type === 'test' &&
        !data.skip && !data.todo && !fileWrapper) {
      passed++;
    }
    if (type !== 'test:summary' || data.file !== undefined) continue;
    const {failed, cancelled, skipped, todo} = data.counts;
    yield JSON.stringify({passed, failed, cancelled, skipped, todo}) + '\n';
  }
}
