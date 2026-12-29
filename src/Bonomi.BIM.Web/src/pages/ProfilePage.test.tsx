import { render, screen } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { describe, expect, it, vi } from 'vitest';
import { ProfilePage, type ProfileApi } from './ProfilePage';
import type { CurrentUser } from '../api/types';

const me = (extra: Partial<CurrentUser> = {}): CurrentUser => ({
  id: 'u1', email: 'admin@bim.local', roles: ['SuperAdmin'], permissions: [], twoFactorEnabled: true, mfaRequired: true, mfaSatisfied: true, displayName: 'Alcimar', ...extra,
});

function renderPage(user = me()) {
  const api: ProfileApi = {
    updateMyName: vi.fn(() => Promise.resolve()), changeMyEmail: vi.fn(() => Promise.resolve()),
    changeMyPassword: vi.fn(() => Promise.resolve()), resetMyMfa: vi.fn(() => Promise.resolve()),
  };
  const cb = { onChanged: vi.fn(), onSessionEnded: vi.fn(), onSetupMfa: vi.fn() };
  render(<ProfilePage api={api} user={user} {...cb} />);
  return { api, ...cb };
}

describe('ProfilePage (SDD §40)', () => {
  it('muda o nome sem sair', async () => {
    const { api, onChanged, onSessionEnded } = renderPage();
    const name = screen.getByLabelText(/^nome/i);
    await userEvent.clear(name);
    await userEvent.type(name, 'Alcimar B');
    await userEvent.click(screen.getByRole('button', { name: /salvar nome/i }));
    expect(api.updateMyName).toHaveBeenCalledWith('Alcimar B');
    expect(onChanged).toHaveBeenCalled();
    expect(onSessionEnded).not.toHaveBeenCalled();
  });

  it('muda o e-mail com a senha atual e entra de novo', async () => {
    const { api, onSessionEnded } = renderPage();
    await userEvent.type(screen.getByLabelText(/novo e-mail/i), 'alcimar@bim.local');
    await userEvent.type(screen.getByLabelText(/senha atual para trocar o e-mail/i), 'Atual!Senha-123');
    await userEvent.click(screen.getByRole('button', { name: /trocar e-mail/i }));
    expect(api.changeMyEmail).toHaveBeenCalledWith('alcimar@bim.local', 'Atual!Senha-123');
    expect(onSessionEnded).toHaveBeenCalled();
  });

  it('muda a senha só quando a confirmação confere', async () => {
    const { api, onSessionEnded } = renderPage();
    await userEvent.type(screen.getByLabelText(/^senha atual$/i), 'Atual!Senha-123');
    await userEvent.type(screen.getByLabelText(/^nova senha$/i), 'N0va!Senha-Forte');
    await userEvent.type(screen.getByLabelText(/repita a nova senha/i), 'N0va!Senha-Fort');
    const button = screen.getByRole('button', { name: /trocar senha/i });
    expect(button).toBeDisabled();
    await userEvent.type(screen.getByLabelText(/repita a nova senha/i), 'e');
    await userEvent.click(button);
    expect(api.changeMyPassword).toHaveBeenCalledWith('Atual!Senha-123', 'N0va!Senha-Forte');
    expect(onSessionEnded).toHaveBeenCalled();
  });

  it('mostra senha errada e não encerra a sessão', async () => {
    const { api, onSessionEnded } = renderPage();
    (api.resetMyMfa as ReturnType<typeof vi.fn>).mockRejectedValueOnce(new Error('Senha atual incorreta.'));
    await userEvent.type(screen.getByLabelText(/senha atual para trocar o mfa/i), 'x');
    await userEvent.type(screen.getByLabelText(/código do autenticador/i), '123456');
    await userEvent.click(screen.getByRole('button', { name: /trocar autenticador/i }));
    expect(api.resetMyMfa).toHaveBeenCalledWith('x', '123456');
    expect(await screen.findByText(/senha atual incorreta/i)).toBeInTheDocument();
    expect(onSessionEnded).not.toHaveBeenCalled();
  });

  it('sem MFA, oferece ativar', async () => {
    const { onSetupMfa } = renderPage(me({ twoFactorEnabled: false, mfaRequired: false }));
    await userEvent.click(screen.getByRole('button', { name: /ativar mfa/i }));
    expect(onSetupMfa).toHaveBeenCalled();
  });
});
