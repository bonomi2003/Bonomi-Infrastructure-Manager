import { useCallback, useEffect, useState } from 'react';
import Alert from '@mui/material/Alert';
import Box from '@mui/material/Box';
import Button from '@mui/material/Button';
import Dialog from '@mui/material/Dialog';
import DialogActions from '@mui/material/DialogActions';
import DialogContent from '@mui/material/DialogContent';
import DialogTitle from '@mui/material/DialogTitle';
import IconButton from '@mui/material/IconButton';
import MenuItem from '@mui/material/MenuItem';
import Paper from '@mui/material/Paper';
import Stack from '@mui/material/Stack';
import Table from '@mui/material/Table';
import TableBody from '@mui/material/TableBody';
import TableCell from '@mui/material/TableCell';
import TableHead from '@mui/material/TableHead';
import TableRow from '@mui/material/TableRow';
import TextField from '@mui/material/TextField';
import Tooltip from '@mui/material/Tooltip';
import Typography from '@mui/material/Typography';
import DeleteIcon from '@mui/icons-material/DeleteOutlineOutlined';
import type { EnvironmentInfo, ProjectInfo, SaveEnvironment, SaveProject } from '../api/types';
import { KIND_LABELS } from '../lib/environments';

export interface EnvironmentsApi {
  listProjects: () => Promise<ProjectInfo[]>;
  createProject: (body: SaveProject) => Promise<ProjectInfo>;
  createEnvironment: (body: SaveEnvironment) => Promise<EnvironmentInfo>;
  deleteEnvironment: (id: string) => Promise<void>;
}

interface Props {
  api: EnvironmentsApi;
  canManage: boolean;
  /** Avisa o painel para recarregar o seletor de ambiente. */
  onChanged?: () => void;
}

type Dialogs = { kind: 'project' } | { kind: 'environment' } | null;

/** Configurações → Projetos e ambientes (SDD §19.1, EP03). */
export function EnvironmentsPage({ api, canManage, onChanged }: Props) {
  const [projects, setProjects] = useState<ProjectInfo[] | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [dialog, setDialog] = useState<Dialogs>(null);
  const [name, setName] = useState('');
  const [company, setCompany] = useState('');
  const [projectId, setProjectId] = useState('');
  const [kind, setKind] = useState('Production');

  const load = useCallback(async () => {
    try { setProjects(await api.listProjects()); setError(null); }
    catch (e) { setError((e as Error).message); }
  }, [api]);
  useEffect(() => { void load(); }, [load]);

  const open = (d: Dialogs) => {
    setName(''); setCompany(''); setKind('Production'); setProjectId(projects?.[0]?.id ?? ''); setDialog(d);
  };

  const run = async (action: () => Promise<unknown>) => {
    try { await action(); setDialog(null); await load(); onChanged?.(); }
    catch (e) { setError((e as Error).message); }
  };

  const create = () => dialog?.kind === 'project'
    ? run(() => api.createProject({ name: name.trim(), company: company.trim() || null, description: null }))
    : run(() => api.createEnvironment({ projectId, name: name.trim(), kind, description: null }));

  return (
    <Box>
      <Stack direction="row" sx={{ alignItems: 'center', mb: 2, gap: 1, flexWrap: 'wrap' }}>
        <Typography variant="h5" sx={{ fontWeight: 700, flexGrow: 1 }}>Projetos e ambientes</Typography>
        {canManage && <Button variant="outlined" onClick={() => open({ kind: 'project' })}>Novo projeto</Button>}
        {canManage && <Button variant="contained" disabled={!projects?.length} onClick={() => open({ kind: 'environment' })}>Novo ambiente</Button>}
      </Stack>
      {error && <Alert severity="error" sx={{ mb: 2 }} onClose={() => setError(null)}>{error}</Alert>}
      {projects?.map((p) => (
        <Paper key={p.id} sx={{ mb: 2, overflowX: 'auto' }}>
          <Box sx={{ px: 2, pt: 2 }}>
            <Typography variant="subtitle1" sx={{ fontWeight: 700 }}>{p.name}</Typography>
            {p.company && <Typography variant="caption" color="text.secondary">{p.company}</Typography>}
          </Box>
          <Table size="small">
            <TableHead>
              <TableRow>
                <TableCell>Ambiente</TableCell><TableCell>Tipo</TableCell><TableCell align="right">Servidores</TableCell>
                <TableCell align="right">Aplicações</TableCell>{canManage && <TableCell />}
              </TableRow>
            </TableHead>
            <TableBody>
              {p.environments.length === 0 && (
                <TableRow><TableCell colSpan={5}><Typography variant="body2" color="text.secondary">Nenhum ambiente.</Typography></TableCell></TableRow>
              )}
              {p.environments.map((e) => {
                const inUse = e.servers + e.applications > 0;
                return (
                  <TableRow key={e.id}>
                    <TableCell>{e.name}</TableCell>
                    <TableCell>{KIND_LABELS[e.kind] ?? e.kind}</TableCell>
                    <TableCell align="right">{e.servers}</TableCell>
                    <TableCell align="right">{e.applications}</TableCell>
                    {canManage && (
                      <TableCell align="right">
                        <Tooltip title={inUse ? 'Mova os servidores e aplicações antes de excluir' : 'Excluir'}>
                          <span>
                            <IconButton size="small" aria-label={`Excluir ${e.name}`} disabled={inUse}
                              onClick={() => run(() => api.deleteEnvironment(e.id))}>
                              <DeleteIcon fontSize="small" />
                            </IconButton>
                          </span>
                        </Tooltip>
                      </TableCell>
                    )}
                  </TableRow>
                );
              })}
            </TableBody>
          </Table>
        </Paper>
      ))}

      <Dialog open={dialog !== null} onClose={() => setDialog(null)} fullWidth maxWidth="xs">
        <DialogTitle>{dialog?.kind === 'project' ? 'Novo projeto' : 'Novo ambiente'}</DialogTitle>
        <DialogContent>
          <Stack spacing={2} sx={{ mt: 1 }}>
            {dialog?.kind === 'environment' && (
              <TextField select label="Projeto" value={projectId} onChange={(e) => setProjectId(e.target.value)}>
                {projects?.map((p) => <MenuItem key={p.id} value={p.id}>{p.name}</MenuItem>)}
              </TextField>
            )}
            <TextField label={dialog?.kind === 'project' ? 'Nome do projeto' : 'Nome do ambiente'} value={name}
              onChange={(e) => setName(e.target.value)} autoFocus />
            {dialog?.kind === 'project'
              ? <TextField label="Empresa" value={company} onChange={(e) => setCompany(e.target.value)} />
              : (
                <TextField select label="Tipo" value={kind} onChange={(e) => setKind(e.target.value)}>
                  {Object.entries(KIND_LABELS).map(([k, label]) => <MenuItem key={k} value={k}>{label}</MenuItem>)}
                </TextField>
              )}
          </Stack>
        </DialogContent>
        <DialogActions>
          <Button onClick={() => setDialog(null)}>Cancelar</Button>
          <Button variant="contained" disabled={!name.trim() || (dialog?.kind === 'environment' && !projectId)} onClick={() => void create()}>Criar</Button>
        </DialogActions>
      </Dialog>
    </Box>
  );
}
