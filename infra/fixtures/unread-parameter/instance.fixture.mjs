const replay = (_t, jobName, stepName) => replayCommand(script(step(job(jobName), stepName)))

function recordedImage(t) {
  return replay(t, 'staging', 'Record deployment')
}

export { recordedImage }
