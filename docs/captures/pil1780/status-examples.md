The issue's nine flights in two groups

pilot status:
```
queued (5): held, at the latest until 10:50: the 5-hour window is 71 % spent (the limit is 100 %), so no new worker starts until it has room
  PDF558  Title of PDF558
  PDF559  Title of PDF559
  PDF320  Title of PDF320
  PDF321  Title of PDF321
  PDF596  Title of PDF596
queued (4): held, at the latest until 10:50: the 5-hour window is 98 % spent (the limit is 100 %), so no new worker starts until it has room
  PIL1768  Title of PIL1768
  TIA2710  Title of TIA2710
  PIL1774  Title of PIL1774
  PIL1778  Title of PIL1778
```

markdown status:
```
- **queued (5)** held, at the latest until 10:50: the 5-hour window is 71 % spent (the limit is 100 %), so no new worker starts until it has room
  - PDF558 Title of PDF558
  - PDF559 Title of PDF559
  - PDF320 Title of PDF320
  - PDF321 Title of PDF321
  - PDF596 Title of PDF596
- **queued (4)** held, at the latest until 10:50: the 5-hour window is 98 % spent (the limit is 100 %), so no new worker starts until it has room
  - PIL1768 Title of PIL1768
  - TIA2710 Title of TIA2710
  - PIL1774 Title of PIL1774
  - PIL1778 Title of PIL1778
```

A mixed queue (one group of two, two of one)

pilot status:
```
queued (2): held, at the latest until 10:50: the 5-hour window is 71 % spent (the limit is 100 %), so no new worker starts until it has room
  PIL1768  Title of PIL1768
  PIL1774  Title of PIL1774
queued  TIA2710  Title of TIA2710: waiting for an Opus slot: 3 of 3 flying
queued  PIL1778  Title of PIL1778: waiting for connected flight PIL1700 to land
```

markdown status:
```
- **queued (2)** held, at the latest until 10:50: the 5-hour window is 71 % spent (the limit is 100 %), so no new worker starts until it has room
  - PIL1768 Title of PIL1768
  - PIL1774 Title of PIL1774
- **queued** TIA2710 Title of TIA2710: waiting for an Opus slot: 3 of 3 flying
- **queued** PIL1778 Title of PIL1778: waiting for connected flight PIL1700 to land
```

