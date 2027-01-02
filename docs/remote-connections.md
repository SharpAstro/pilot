# Remote connections

A paired device can reach this computer's pilot from another network: the laptop in the office, later the phone. It is
off until you allow it, and one switch ends it.

On the laptop there is nothing new to open. Its pilot window and its command line look for this computer on their network
first, and go through the relay when it is not there ([Connecting from a laptop](#connecting-from-a-laptop)).

## How a device gets in

Your devices are paired at home, by typing a code on each. That pairing gives each of the two a key that the other knows.
From another network both of them connect to a relay at Cloudflare, which joins the two connections and passes on what
they say.

Four things have to be right, and each one alone lets nobody in:

1. **The device's key.** Both ends prove the key they were paired with, and everything between them is encrypted with it.
   The relay cannot read it, change it or send it a second time.
2. **The login.** The device signs in with GitHub, as the same account as this computer. The computer checks the login
   itself and does not take the relay's word for it. A login never stands in for the device's key.
3. **The relay's own door.** This computer shows it a certificate for a key that stays in its TPM chip, where it has one.
4. **Your switch.** Remote connections are allowed at this computer, and for this device.

A device is never paired over a remote connection. That takes both screens in one place.

## What a device may do

| | |
| --- | --- |
| It sees | the flights, cards, sessions and merges in play, the last decisions, the chat with the watchtower, its own jobs with their output, and how pilot stands (maintenance, autopilot, the watchtower) |
| It may | write to the watchtower, read cards, answer or dismiss the cards that are for you, and cancel its own jobs |
| It asks, and you approve | a job, a merge, a landing, failed checks run again, a card that rings, an update, a restart |
| It never does | change a setting, pair or remove a device, change who may connect, read a transcript, a file or another job, see the audit log, your Claude account or your SSH connections |

What you or a session wrote into these is shown as it is written.

**A job is a command, and can do on this computer whatever you can.** So it can also read a file or change a setting for a
device that may not do that itself. The approval is what stands between the two: read the command before you allow it.

These are lists of what is allowed. A new command, page or kind of change is not possible remotely until somebody puts it
on one of them, and a test fails when it is on none.

Before a command, the device takes a ticket from the computer. It is good once and for two minutes, so nothing that was
sent before can be sent again.

What came remotely says so: on a card, in the decisions, and in front of the words that the watchtower reads. It never
counts as your own word, so the watchtower does nothing on it that it may only do on yours.

## Connecting from a laptop

The laptop needs two things, once: it is signed in with GitHub, and registered with the relay. Both are steps in its own
settings, under "Remote connections". Its switch can stay off, which is for the other way round.

From then on:

- **It looks on its own network first**, for two seconds. Less is possible remotely, so the direct way is taken wherever
  there is one.
- **The relay comes next, by itself.** The laptop's own pilot connects, as it has the login and the certificate. The
  window and the command line get the connection from it. So no other program there needs the login, and no other computer
  may ask it for a connection.
- **The window says so.** This computer is called "DU1 (remote)" in the bar on every page, and its row on the Fleet page
  says "connected remotely". What is not possible remotely is not offered, or says that it works only on the same network.
  What waits for your approval says where and until when, in the place where you pressed it.
- **The command line works as at home:** `pilot --node DU1 status`. `pilot nodes` says that the computer is connected
  remotely, or why it is not reached.
- **A change of network ends what is open**, and the laptop looks again, on its own network first. So at home it is back on
  the direct way by itself.
- **When it does not work**, the row says why: no network, the relay or this computer refuses the laptop, or this computer
  is off or does not allow remote connections. The relay is then asked again after 3 seconds, and each time after twice as
  long, up to a minute; after a refusal it starts with 20 seconds and goes up to 3 minutes.

An assistant on the laptop can read what you can read there. It cannot command this computer remotely.

The first copy of a busy computer's state has a few megabytes, and is compressed to about a fifth on the way (3.6 MB to
0.75 MB, measured on a desktop). After a break only what changed is sent.

## What waits for your approval

A request that is yours alone has a card at this computer, for five minutes: Allow it, Deny it, or Block this device. No
device can answer it, and no assistant can either. The question is in pilot's own words. The one thing in it that the
device wrote is the command of a job, which is shown whole and marked as such, with the repo or the flight that it runs in.
It is one line of at most 300 characters, and a command with characters in it that nobody would see is refused. What is done
is what the card showed: when that changed meanwhile, the request is void.

A device gets three such cards and then one more every ten minutes. Once you have denied one, it is not asked for again
for ten minutes.

### For a whole session

For jobs, and for running failed checks again, there is a further answer: "Allow for this session". That device then does
the same kind of thing without asking. Everything else you are asked about every time, and so are other devices.

It ends:

- an hour after you allowed it, at the latest
- once the device has been disconnected for five minutes, so a tunnel does not end it and a closed laptop does
- with "Revoke permission" on the Settings page (`pilot settings setup remote-revoke <name>`), which an assistant may do for
  you too
- when you disconnect or block the device, switch remote connections off, or restart pilot

Jobs that run by then go on, so you can start a long one and close the laptop. Only blocking a device, or removing its
pairing, ends its jobs too.

For that time, whoever has the device in their hands can run anything on this computer.

### In the Claude app too

"Approve in the Claude app" (`pilot settings set remote-approve-in-claude on`) has the same question asked in the Claude
app, for when you are away from this computer. It is off until you switch it on, at this computer. The watchtower puts the
question to you there, over its Remote Control session, and pilot trusts it with nothing:

- pilot writes the question. When a word of it differs, pilot has it refused before you see it.
- The answer is what Claude Code itself reports about that very question. What the watchtower says or does approves nothing.
- It is the app of the Claude account that this computer is signed in to. Once you change that account, the app of the one
  before is asked nothing more, and an answer from there does not count.
- Whoever answers first decides. The question goes away in the other place, and nothing is done twice.

Whoever is signed in to your Claude account can approve there. A laptop that is a paired device and has your Claude account
on it can then ask and approve, so think twice before you switch this on for one that you carry around unlocked.

## The audit log

`%LOCALAPPDATA%\pilot2\audit\remote-<year>-<month>.jsonl` (`~/.local/share/pilot2/audit` on Linux) has a line for:

- every connection, with its end, how long it lasted and how much was asked for, and what broke it: the network, or somebody who changed something on the way
- every try that did not get in, one that broke off as it began too
- every request, those that only read too, with its result and the reason. A page that is open reads the same again every
  few seconds, as the chat does: that has one line, and another one every ten minutes for as long as it goes on. A read that
  asks for something else, as another filter or a search does, has a line of its own
- every approval that was asked for, and who gave or denied it, here or in the Claude app
- every permission for a session, with its beginning and its end, and each job that ran under it, with its command
- every change of the switches
- who may connect, as you allow remote connections: the devices, and the GitHub account whose login counts, which is the one that this computer is signed in as
- every change of that while they are allowed: a device that is paired or unpaired, here or with the fleet, and a sign-in with GitHub or a sign-out

Each change says who made it: you, a session of yours, the fleet, or pilot itself, as when something has had its time.

A line is written before its request is carried out. When it cannot be written, the request is refused and every remote
connection ends. The lines are numbered, so a missing one shows. pilot never trims the log or deletes any of it.

Whoever keeps trying does not decide how long the log gets. Thirty tries at once have a line each, and one more every five
seconds. The others are counted, as are those that come while the log cannot be written, and the log says how many there
were. Where pilot could not write the end of a connection, as in a power cut or with a full disk, it does so at its next
start, or once the log can be written again. A permission for a session is over whenever pilot starts, so after a power cut
the line of that start is its end.

## Ending it

Each of these is in force at once and ends what is open:

- the switch "Allow remote connections" (`pilot settings set remote-connections off`)
- blocking one device (`pilot settings setup remote-block <name>`); it stays paired for your own network
- removing its pairing, on the Fleet page (`pilot grants revoke <id>`)

An assistant may do each of these for you, and the log says that it did. It may never let anybody in.

## What this does not protect from

- **Somebody with your unlocked device in their hands.** Until you block it, they see what the device sees and may do
  what it may do, and while you allow it jobs for its session, that is everything. They cannot approve anything, unless you
  approve in the Claude app and your Claude account is on that device too. Each thing they do is in the log.
- **Whoever controls this computer.** They need no remote connection, and could change the log's files.
- **What the relay sees.** It knows which device is connected to which computer, when, and how many bytes went through.
- **An outage.** Without Cloudflare, Google or GitHub there is no remote connection. At home everything goes on.

A connection lasts an hour at the longest, and no longer than its login; then the device connects anew. A device has at
most eight at a time, and one that asks for too much is cut off.
