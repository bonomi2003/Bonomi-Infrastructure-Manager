import { useState } from 'react';
import Alert from '@mui/material/Alert';
import Button from '@mui/material/Button';
import Dialog from '@mui/material/Dialog';
import DialogActions from '@mui/material/DialogActions';
import DialogContent from '@mui/material/DialogContent';
import DialogContentText from '@mui/material/DialogContentText';
import DialogTitle from '@mui/material/DialogTitle';
import MenuItem from '@mui/material/MenuItem';
import Stack from '@mui/material/Stack';
import TextField from '@mui/material/TextField';
import type { CreateDatabase, OperationAccepted } from '../api/types';
import { newDatabaseNameError } from '../lib/databases';

interface Props {
  servers: { id: string; name: string }[];
  create: (serverId: string, body: CreateDatabase) => Promise<OperationAccepted>;
  onCreated: (name: string, serverName: string, accepted: OperationAccepted) => void;
  onClose: () => void;
}

const models = [
  { value: 'FULL', label: 'FULL (backups de log, ponto no tempo e sincronização)' },
  { value: 'SIMPLE', label: 'SIMPLE (só backups completos)' },
  { value: 'BULK_LOGGED', label: 'BULK_LOGGED' },
];

/** Cria um banco pelo agente com AUTO_CLOSE OFF e PAGE_VERIFY CHECKSUM (SDD §25, D31). */
export function NewDatabaseDialog({ servers, create, onCreated, onClose }: Props) {
  const [serverId, setServerId] = useState(servers[0]?.id ?? '');
  const [name, setName] = useState('');
  const [model, setModel] = useState('FULL');
  const [collation, setCollation] = useState('');
  const [saving, setSaving] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const nameError = name ? newDatabaseNameError(name) : null;

  const submit = async () => {
    setSaving(true);
    setError(null);
    try {
      const accepted = await create(serverId, { name: name.trim(), recoveryModel: model, collation: collation.trim() || null });
      onCreated(name.trim(), servers.find((s) => s.id === serverId)?.name ?? '', accepted);
    } catch (e) {
      setError(e instanceof Error ? e.message : String(e));
    } finally {
      setSaving(false);
    }
  };

  return (
    <Dialog open onClose={onClose} maxWidth="sm" fullWidth>
      <DialogTitle>Novo banco</DialogTitle>
      <DialogContent>
        <DialogContentText sx={{ mb: 2 }}>
          O agente cria o banco com AUTO_CLOSE desligado e PAGE_VERIFY CHECKSUM. O primeiro backup completo sai sozinho no próximo ciclo.
        </DialogContentText>
        <Stack spacing={2}>
          <TextField select label="Servidor" value={serverId} onChange={(e) => setServerId(e.target.value)} size="small">
            {servers.map((s) => <MenuItem key={s.id} value={s.id}>{s.name}</MenuItem>)}
          </TextField>
          <TextField label="Nome do banco" value={name} onChange={(e) => setName(e.target.value)} size="small" autoFocus
            error={!!nameError} helperText={nameError ?? 'Letras, números, _ ou -'} />
          <TextField select label="Modelo de recuperação" value={model} onChange={(e) => setModel(e.target.value)} size="small">
            {models.map((m) => <MenuItem key={m.value} value={m.value}>{m.label}</MenuItem>)}
          </TextField>
          <TextField label="Collation (opcional)" value={collation} onChange={(e) => setCollation(e.target.value)} size="small"
            placeholder="Latin1_General_CI_AI" helperText="Em branco usa a collation do servidor." />
          {error && <Alert severity="error">{error}</Alert>}
        </Stack>
      </DialogContent>
      <DialogActions>
        <Button onClick={onClose}>Cancelar</Button>
        <Button variant="contained" disabled={saving || !serverId || !name || !!newDatabaseNameError(name)} onClick={() => void submit()}>Criar</Button>
      </DialogActions>
    </Dialog>
  );
}
