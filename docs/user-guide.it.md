# Guida utente OnlyWinget

OnlyWinget riunisce liste riutilizzabili di applicazioni, ricerca WinGet e aggiornamenti delle app e di Windows. I nomi seguenti seguono l'interfaccia italiana; la lingua inglese è disponibile nelle impostazioni.

## Prima di iniziare

Per usare WinGet e PowerShell 7, le rispettive cartelle devono essere attendibili e indicate con percorsi assoluti in `PATH`. OnlyWinget ignora le voci relative e cerca Windows PowerShell nella cartella di sistema di Windows.

Avvia `OnlyWinget.exe` dopo l'installazione o l'estrazione completa dello ZIP. Verifica i [requisiti](../README.md#requirements). L'app legge le funzionalità disponibili e carica il workspace locale; gli errori di caricamento vanno risolti prima di salvare nuovi dati.

Il menu contiene Home, Pacchetti, Aggiornamenti, Sorgenti, Attività e Impostazioni. Cerca è una modalità di Pacchetti. Apri log consente di accedere alla diagnostica anche dal menu laterale.

```mermaid
flowchart TD
    Start["Avvia OnlyWinget"] --> Load["Carica workspace e verifica funzionalità"]
    Load --> Ready{"Caricamento riuscito?"}
    Ready -->|"No"| Error["Leggi l'errore e consulta il recupero dati"]
    Ready -->|"Sì"| Home["Home: stato, preset attivo e metriche del PC"]
    Home --> Packages["Pacchetti: Preset o Cerca"]
    Home --> Updates["Aggiornamenti: WinGet o Windows Update"]
    Home --> Sources["Sorgenti"]
    Home --> Activity["Attività e log"]
    Home --> Settings["Impostazioni"]
```

Home mostra CPU, memoria, disco, uptime, versione di Windows e connettività, oltre allo stato operativo. Questi valori si aggiornano ogni 5 secondi finché Home è aperta e la finestra non è ridotta a icona. Le metriche non sostituiscono una diagnosi completa della salute del PC.

Per cambiare la larghezza di una colonna di una tabella, trascina il bordo destro dell'intestazione. Da tastiera, premi Tab finché un'intestazione di colonna riceve il focus, passa da una colonna all'altra con le frecce Sinistra e Destra e cambia la larghezza con Ctrl+Sinistra e Ctrl+Destra. Una colonna non può essere più stretta della sua larghezza minima.

## 1. Creare e usare un preset

In **Pacchetti → Preset**, crea una lista con un nome oppure selezionane una esistente. Aggiungi le applicazioni tramite ID e sorgente o dalla modalità Cerca. L'identità comprende entrambi: lo stesso ID da sorgenti diverse può rappresentare due voci distinte.

Importa ed esporta file nel formato `onlywinget.preset.v1`. L'importazione valida il documento e risolve i pacchetti nelle sorgenti abilitate prima di accettare il preset; un nome già esistente viene rifiutato. Un file JSON generico o l'export nativo di WinGet non è un preset OnlyWinget. Ogni campo JSON deve comparire una sola volta nel proprio oggetto. Per esempio, un pacchetto con entrambi i campi `id` e `ID` viene rifiutato.

```mermaid
flowchart TD
    Open["Pacchetti → Preset"] --> Choose{"Crea, importa o seleziona"}
    Choose -->|"Crea"| New["Inserisci un nome"]
    Choose -->|"Importa"| Validate["Valida documento e pacchetti"]
    Choose -->|"Seleziona"| List["Visualizza il preset attivo"]
    New --> List
    Validate -->|"Valido"| List
    Validate -->|"Errore"| Fix["Correggi file, nome o sorgenti e riprova"]
    List --> Edit["Aggiungi, modifica o rimuovi voci; esporta la lista"]
    List --> Select["Seleziona le voci da installare o disinstallare"]
    Select --> Run["Avvia l'azione e consulta gli esiti"]
```

Quando apri un preset, tutti i suoi pacchetti sono selezionati. Le modifiche mantengono la selezione: un pacchetto nuovo viene selezionato, uno modificato conserva la scelta della voce precedente. Solo i pacchetti selezionati, cioè inclusi nell'operazione del preset, vengono installati o disinstallati. Le modifiche persistenti e il cambio del preset sono bloccati durante un'operazione. Se esiste una bozza, applicala oppure scartala prima di cambiare pagina, modalità o preset. Se la modifica è accettata ma il salvataggio fallisce, i campi restano bloccati e Applica riprova il salvataggio: non reinserire la stessa modifica. L'installazione salta un pacchetto già installato, anche quando WinGet elenca lo stesso nome di prodotto con un altro ID (per esempio Google Chrome installato con il setup del fornitore); l'esito indica quell'ID.

Il cambio del preset attivo viene salvato automaticamente quando accettato. Se un’altra istanza ha salvato modifiche, esporta i preset non salvati che vuoi conservare, poi riapri OnlyWinget per ricaricare il workspace. Per gli altri errori, consulta il messaggio e usa Salva workspace per riprovare.

## 2. Cercare e installare applicazioni

Apri **Pacchetti → Cerca**, scrivi un nome o ID e avvia la ricerca. È necessaria almeno una sorgente abilitata. I risultati mostrano nome, ID, sorgente, versione e fornitore quando disponibili.

```mermaid
flowchart TD
    Query["Inserisci nome o ID e premi Cerca o Invio"] --> Search["Interroga le sorgenti abilitate"]
    Search --> Results{"Risultati disponibili?"}
    Results -->|"No"| Check["Controlla query, sorgenti e diagnostica"]
    Check --> Query
    Results -->|"Sì"| Select["Seleziona una o più righe"]
    Select --> Install["Installa direttamente"]
    Select --> Preset["Aggiungi al preset attivo"]
    Install --> Outcome["Leggi esiti e Attività"]
    Preset --> Saved["Voci validate e aggiunte al preset"]
```

L'installazione diretta non richiede un preset. Un errore di una sorgente può lasciare disponibili i risultati delle altre: leggi anche gli avvisi. Le ricerche identiche possono usare una cache in memoria di cinque minuti.

## 3. Aggiornare le applicazioni WinGet

In **Aggiornamenti → WinGet**, avvia una scansione e confronta la versione installata con quella disponibile. Applica le righe selezionate oppure usa **Installa tutti** per tutti i risultati rilevati. **Installa tutti** chiede sempre conferma; la reinstallazione la chiede se **Conferma le azioni distruttive** è attiva. Se il tipo di programma di installazione è cambiato, seleziona il pacchetto interessato e scegli **Disinstalla e reinstalla**. OnlyWinget attende la rimozione della copia precedente, poi fino a 60 secondi che il suo nome sparisca dall’elenco delle app installate, installa quella nuova anche se il nome è ancora presente e conserva gli esiti di ogni fase. Se una sorgente non risponde durante la scansione, l’app conserva le sue righe precedenti e la selezione mentre aggiorna le altre sorgenti.

```mermaid
flowchart TD
    Scan["Scansiona le sorgenti abilitate"] --> Rows["Esamina gli aggiornamenti rilevati"]
    Rows --> Apply["Applica la selezione"]
    Rows --> All["Installa tutti gli aggiornamenti rilevati"]
    Apply --> Execute["Esegui il batch"]
    All --> Confirm["Conferma"]
    Confirm --> Execute
    Execute --> Outcome{"Esito del batch"}
    Outcome -->|"Riuscito"| Rescan["Nuova scansione automatica"]
    Outcome -->|"Fallito o annullato"| Keep["Conserva esiti, diagnostica e righe pendenti"]
    Keep --> Check["Verifica lo stato installato prima di riprovare"]
    Check --> Rows
```

Una pagina mostra solo gli errori delle proprie operazioni, fino alla successiva operazione di quella pagina. Gli errori che riguardano tutta l'app, come il caricamento o il salvataggio del workspace, compaiono nella Home e nella pagina in uso, fino alla successiva operazione. **Attività** li registra tutti.

**Annulla è una richiesta di interruzione.** Non garantisce che l'installer attivo completi o annulli il proprio lavoro. Gli esiti distinguono operazioni già concluse, pacchetto attivo non confermato e pacchetti mai avviati. Un errore o una cancellazione non provoca una nuova scansione automatica; le scansioni manuali conservano l'esito nella colonna **Stato** delle righe ancora in elenco.

Al termine di un'installazione, un aggiornamento o una disinstallazione, la barra in alto riassume i pacchetti: riusciti, saltati perché già installati, non riusciti, interrotti e non avviati. Indica il nome di quelli non riusciti o interrotti; **Vedi Log Attività** apre il motivo di ciascuno. Se tutti i pacchetti sono riusciti, la barra si chiude da sola. Altrimenti resta visibile finché non scegli **Chiudi** o avvii un'altra operazione.

Durante un'operazione, i comandi che ne avvierebbero un'altra sono disattivati in tutte le pagine. Una richiesta che arriva comunque, per esempio Invio nella casella di ricerca, l'incolla in un preset o l'interruttore di una sorgente, non viene avviata: la barra di avanzamento in alto segnala che è già in corso un'altra operazione. **Annulla** in una pagina interrompe l'operazione in corso, anche se avviata da un'altra pagina.

## 4. Usare Windows Update

Apri **Aggiornamenti → Windows Update**. Le opzioni software, driver, Microsoft Update e aggiornamenti facoltativi sono separate. Per impostazione iniziale è selezionato il software; driver e facoltativi non sono inclusi. Seleziona almeno software o driver, poi avvia la scansione. Come Impostazioni di Windows, la scansione interroga anche gli altri servizi di aggiornamento registrati sul PC, per esempio il servizio Windows Insider che distribuisce i cumulativi sulle build Insider; vedi [servizi di aggiornamento](operations.md#update-services). Se uno di questi servizi aggiuntivi fallisce o non risponde entro 2 minuti, l'app conserva gli altri risultati e mostra in **Attività** un avviso con il nome del servizio; in questo caso l'elenco può essere incompleto.

```mermaid
flowchart TD
    Options["Scegli tipi di aggiornamenti e opzioni"] --> Scan["Avvia scansione"]
    Scan --> Review["Esamina KB, titolo e metadati"]
    Review --> Select["Seleziona le righe da scaricare o installare"]
    Review --> All["Installa tutti gli aggiornamenti disponibili e visibili"]
    Select --> Validate["Verifica ID e revisione degli aggiornamenti"]
    All --> Validate
    Validate --> Jobs["Accetta le EULA ed esegui l'azione richiesta"]
    Jobs --> Outcome["Conserva esiti e avvisi di riavvio"]
    Jobs --> Cancel["Annulla: richiedi abort e attendi pulizia nativa"]
    Cancel --> Outcome
    Outcome --> Check["Se lo stato è incerto, controlla Windows Update prima di riprovare"]
```

**Installa tutti** esclude i risultati nascosti e installa gli aggiornamenti disponibili della scansione in corso; chiede sempre conferma. Per gestire quelli nascosti, attiva **Aggiornamenti nascosti** e avvia un'altra scansione. Seleziona le righe e usa **Nascondi** o **Mostra** per cambiarne la visibilità. Apri **Cronologia** per consultare gli esiti per categoria e disinstallare le voci idonee. Se Windows richiede un riavvio, scegli **Riavvia** e conferma: l'app lo chiede sempre. Puoi annullare un riavvio pianificato dalla stessa pagina.

Avviando l'installazione, l'app accetta le EULA degli aggiornamenti selezionati dopo aver verificato la selezione completa. La gravità MSRC appare quando disponibile; il campo riavvio indica lo stato rilevato, non una previsione per ogni installazione futura.

Il fallback PowerShell serve quando COM non è attivabile: non ripete automaticamente un'installazione COM fallita. Windows Update viene eseguito in un processo separato. Annulla richiede l’interruzione nativa e concede fino a 30 secondi per la pulizia. Se l’interruzione o la pulizia nativa non sono confermate, l’app segnala uno stato incerto. Gli aggiornamenti già elaborati prima dell’annullamento conservano l’esito in **Stato** e in **Attività**, con l’avviso di riavvio quando serve; quelli del servizio interrotto non hanno un esito, quindi controlla la **Cronologia**. La cancellazione non effettua rollback; consulta il servizio Windows Update prima di un nuovo tentativo. Per i limiti delle prove reali, vedi [Operazioni](operations.md#windows-update-metadata).

## 5. Gestire le sorgenti

In **Sorgenti**, aggiorna l'elenco per vedere le sorgenti configurate in WinGet. Se l’elenco restituito da WinGet è illeggibile, OnlyWinget mantiene quello precedente e mostra un errore. Abilita o disabilita localmente le sorgenti da usare nelle ricerche. Questa preferenza non rimuove la sorgente da WinGet. Le sorgenti predefinite `winget`, `msstore` e `winget-font` sono indicate come tali e non si possono rimuovere da questa pagina.

| Azione | Privilegi e risultato |
| --- | --- |
| Ricaricare l'elenco | Disponibile senza elevazione; preserva URL e preferenze locali. |
| Aggiornare metadati | Esegue l'aggiornamento delle sorgenti tramite WinGet. |
| Abilitare/disabilitare | Salva una preferenza locale; non richiede amministratore. |
| Aggiungere/rimuovere/ripristinare | Richiede OnlyWinget avviato come amministratore; modifica la configurazione WinGet. |

```mermaid
flowchart TD
    Sources["Apri Sorgenti"] --> Action{"Scegli un'azione"}
    Action -->|"Abilita o disabilita"| Save["Salva la preferenza locale"]
    Action -->|"Ricarica o aggiorna"| Refresh["Esegui il comando e consulta l'esito"]
    Action -->|"Aggiungi, rimuovi o ripristina"| Admin{"App elevata?"}
    Admin -->|"No"| Restart["Riavvia come amministratore se vuoi procedere"]
    Admin -->|"Sì"| Native["Valida input ed esegui WinGet"]
    Native --> Result["Controlla esito e persistenza delle preferenze"]
```

OnlyWinget valida gli input; gli esiti di accesso e registrazione provengono da WinGet. Se una modifica nativa riesce ma il salvataggio locale fallisce, ricarica l'elenco prima di riprovare. Annullare non ripristina una modifica già completata.

## 6. Attività e log diagnostici

In **Attività** le voci sono raggruppate per giorno locale. Filtra per testo, gravità e categoria, copia i dettagli o esporta la cronologia. Cancella e Annulla riguardano la cronologia delle attività.

**Apri log** mostra invece i messaggi diagnostici con filtro, copia, esportazione e svuotamento. Lo svuotamento richiede conferma all'interno del visualizzatore; annullarla lascia i log invariati. Se la scrittura, l'esportazione o la cancellazione fallisce, leggi l'errore prima di riprovare. Controlla il testo esportato prima di condividerlo: può contenere percorsi e indirizzi delle sorgenti.

## 7. Impostazioni

Apri **Impostazioni** per scegliere lingua di sistema/inglese/italiano e tema di sistema/chiaro/scuro, conferme, diagnostica e livello dei log. Testi, numeri e date seguono la lingua scelta; i log tecnici e l'output di WinGet e Windows mantengono la propria, e le voci di Attività restano nella lingua in uso quando sono state registrate. **Conferma le azioni distruttive** riguarda la disinstallazione di pacchetti o aggiornamenti di Windows, la reinstallazione di pacchetti, il comando **Nascondi** per gli aggiornamenti di Windows, la rimozione di preset o sorgenti, il ripristino di sorgenti o preferenze e lo svuotamento della cronologia attività. Il riavvio di Windows e **Installa tutti** chiedono conferma anche quando è disattivata. Le preferenze includono anche la prosecuzione dopo un errore e l'opzione di bypass della verifica hash degli installer.

Le modifiche si salvano automaticamente. Se il salvataggio o il ripristino non riesce, la pagina mostra un errore e torna alle impostazioni in uso. Il bypass hash modifica il controllo eseguito da WinGet e resta disattivato per impostazione predefinita. **Reimposta preferenze** richiede conferma se **Conferma le azioni distruttive** è attiva e salva nuovamente i valori iniziali.

Il bypass hash funziona solo dopo che un amministratore ha eseguito `winget settings --enable InstallerHashOverride`; fino ad allora WinGet rifiuta l'opzione e OnlyWinget prosegue con la verifica dell'hash. I pacchetti per singolo utente non si possono installare o aggiornare mentre OnlyWinget è eseguito come amministratore: avvialo normalmente.

```mermaid
flowchart LR
    Settings["Apri Impostazioni"] --> Change["Modifica una preferenza"]
    Change --> Save["Salvataggio automatico"]
    Settings --> Reset["Reimposta preferenze"]
    Reset --> Confirm["Conferma se richiesto"]
    Confirm --> Save
```

**Ritentativi WinGet** consente da zero a tre tentativi aggiuntivi per pacchetto in caso di errori transitori. Il valore iniziale è uno. I pacchetti bloccati e quelli con versione installata sconosciuta sono esclusi per impostazione predefinita. Attiva le opzioni corrispondenti e ripeti la scansione per includerli quando WinGet lo consente.

## Dati locali e assistenza

Per impostazione predefinita, anche nell'edizione portatile, i dati sono in `%LOCALAPPDATA%\OnlyWinget`: database `onlywinget.db`, `settings.json`, `source-preferences-v1.json` e `logs`. I log ruotano a 10 MiB con un massimo di 14 file riconosciuti / 140 MiB dopo scritture riuscite. Se all'avvio `settings.json` è bloccato e resta illeggibile dopo alcuni brevi tentativi, l'app parte con le impostazioni predefinite e, prima del primo salvataggio, copia il file in `settings.json.unread-<data-ora>`; se la copia non riesce, non viene salvato nulla. Un `settings.json` che non è JSON valido viene rinominato in `settings.json.corrupt-<data-ora>`.

In caso di errori di caricamento o di schema non supportato, preserva i file e segui [le istruzioni di recupero](operations.md#workspace-schema-and-unsupported-databases). Per segnalare un problema, indica versione, percorso operativo ed errore come descritto nel [README](../README.md#support). I test unitari offline non qualificano l'installazione reale delle applicazioni, i privilegi di WinGet né l'esecuzione di Windows Update.
