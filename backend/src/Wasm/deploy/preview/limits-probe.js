// A worker that tries to reach the URL it is sent, and answers with the policy that stopped it.
self.onmessage = async ({ data }) => {
  self.addEventListener("securitypolicyviolation", (e) => self.postMessage(e.effectiveDirective));
  await fetch(data, { mode: "no-cors" }).then(() => self.postMessage("sent"), () => {});
};
