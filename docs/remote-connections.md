# Remote connections

A paired device can reach this computer's pilot from another network: the laptop in the office, later the phone. It is
off until you allow it, and one switch ends it.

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
| It sees | the flights, cards, sessions and merges in play, the last decisions, and the chat with the watchtower |
| It may | write to the watchtower, read cards, and answer or dismiss the cards that are for you |
| It asks, and you approve | a merge, a landing, failed checks run again, a card that rings, an update, a restart |
| It never does | run a command, change a setting, pair or remove a device, change who may connect, read a transcript, a job or a file, see the audit log |

These are lists of what is allowed. A new command, page or kind of change is not possible remotely until somebody puts it
on one of them, and a test fails when it is on none.

Before a command, the device takes a ticket from the computer. It is good once and for two minutes, so nothing that was
sent before can be sent again.

What came remotely says so: on a card, in the decisions, and in front of the words that the watchtower reads. It never
counts as your own word, so the watchtower does nothing on it that it may only do on yours.

## What waits for your approval

A request that is yours alone has a card at this computer, for five minutes: Allow it, Deny it, or Block this device. No
device can answer it, and no assistant can either. The question is in pilot's own words. Nothing that the device wrote is
in it, and what is done is what the card showed: when that changed meanwhile, the request is void.

A device gets three such cards and then one more every ten minutes. Once you have denied one, it is not asked for again
for ten minutes.

### In the Claude app too

"Approve in the Claude app" (`pilot settings set remote-approve-in-claude on`) has the same question asked in the Claude
app, for when you are away from this computer. It is off until you switch it on, at this computer. The watchtower puts the
question to you there, over its Remote Control session, and pilot trusts it with nothing:

- pilot writes the question. When a word of it differs, pilot has it refused before you see it.
- The answer is what Claude Code itself reports about that very question. What the watchtower says or does approves nothing.
- Whoever answers first decides. The question goes away in the other place, and nothing is done twice.

Whoever is signed in to your Claude account can approve there. A laptop that is a paired device and has your Claude account
on it can then ask and approve, so think twice before you switch this on for one that you carry around unlocked.

## The audit log

`%LOCALAPPDATA%\pilot2\audit\remote-<year>-<month>.jsonl` (`~/.local/share/pilot2/audit` on Linux) has a line for:

- every connection, with its end, how long it lasted and how much was asked for, and every try that was turned away
- every request, those that only read too, with its result and the reason
- every approval that was asked for, and who gave or denied it, here or in the Claude app
- every change of the switches, and which session made it when it was not you

A line is written before its request is carried out. When it cannot be written, the request is refused and every remote
connection ends. The lines are numbered, so a missing one shows. pilot never trims the log or deletes any of it.

## Ending it

Each of these is in force at once and ends what is open:

- the switch "Allow remote connections" (`pilot settings set remote-connections off`)
- blocking one device (`pilot settings setup remote-block <name>`); it stays paired for your own network
- removing its pairing, on the Fleet page

An assistant may do the first two for you. It may never let anybody in.

## What this does not protect from

- **Somebody with your unlocked device in their hands.** Until you block it, they see what the device sees and may do
  what it may do. They cannot approve anything, unless you approve in the Claude app and your Claude account is on that
  device too. Each thing they do is in the log.
- **Whoever controls this computer.** They need no remote connection, and could change the log's files.
- **What the relay sees.** It knows which device is connected to which computer, when, and how many bytes went through.
- **An outage.** Without Cloudflare, Google or GitHub there is no remote connection. At home everything goes on.

A connection lasts an hour at the longest, and no longer than its login; then the device connects anew. A device has at
most eight at a time, and one that asks for too much is cut off.
