# Security

Please report a security problem privately through GitHub's form:
https://github.com/HumanGenome/Doorman/security/advisories/new

There is no security email address. Do not open a public issue for a security problem.

Doorman runs inside a Schedule I dedicated server. It opens no port. In the server's `UserData`
folder it reads its settings (`Doorman.json`) and writes the status file (`Doorman.live.json`) and
a copy of the whitelist (`Doorman\whitelist-last-good.json`). Report problems in the game or in
S1DedicatedServers to their own developers.
