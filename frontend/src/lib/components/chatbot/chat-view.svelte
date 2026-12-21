<script module lang="ts">
	import 'katex/dist/katex.min.css';
	import { render, extractDocumentIds, type ResolvedSource } from '#lib/chat/render.js';

	const libraryItemCache = new SvelteMap<string, ResolvedSource>();
</script>

<script lang="ts">
	import { getContext, onMount, tick } from 'svelte';
	import { fade } from 'svelte/transition';
	import { api } from '#lib/api.js';
	import { toast } from 'svelte-sonner';
	import type { ISubscription } from '@microsoft/signalr';
	import {
		onHubEvent,
		type HubConnectionContext,
		type LibraryHintItem
	} from '#lib/state/hub-connection.svelte.js';
	import LibraryHint from '#lib/components/chatbot/LibraryHint.svelte';
	import ChatInput from '#lib/components/chatbot/chat-input.svelte';
	import { SvelteMap, SvelteSet } from 'svelte/reactivity';
	import ChatMessage from '#lib/components/chatbot/ChatMessage.svelte';
	import { ArrowDown } from '@lucide/svelte';
	import type { PendingAttachment } from '#lib/components/chatbot/chat-input.svelte';
	import { projectDocuments } from '#lib/project-documents.js';
	import AddToProjectDialog from '#lib/components/ui/add-to-project-dialog.svelte';

	let {
		chatId,
		initialMessage = null,
		initialAttachmentIds = [],
		projectId,
		includeLibrary = $bindable(false)
	}: {
		chatId: string;
		initialMessage?: string | null;
		initialAttachmentIds?: string[];
		projectId?: string;
		/** Project chats: also search the library outside the project, for every message while it's on */
		includeLibrary?: boolean;
	} = $props();

	type Message = {
		id: string;
		messageRole: 'User' | 'Assistant';
		content: string;
		resolvedSources?: Map<string, ResolvedSource>;
		reasoning?: string;
		createdOn?: string;
		/** Project chats with library search off: library matches outside the project, from this answer's searches */
		libraryHint?: { projectHadHits: boolean; items: LibraryHintItem[] };
	};

	const hub = getContext<HubConnectionContext>('hubConnection');
	const cacheKey = (id: string) => (projectId ? `${projectId}:${id}` : id);

	let messages = $state<Message[]>([]);
	let hasMoreMessages = $state(true);
	let loadingOlder = $state(false);
	let topSentinel: HTMLDivElement | null = $state(null);
	let streamingAssistantId: string | null = null;
	let loading = $state(false);
	let thinking = $state(false);
	let reasoningRoundStart = false;
	let showScrollButton = $state(false);
	let bottomRef = $state<HTMLDivElement | null>(null);
	let userMessageRef = $state<HTMLDivElement | null>(null);
	let assistantMessageRef = $state<HTMLDivElement | null>(null);
	let scrollContainerRef = $state<HTMLDivElement | null>(null);
	let spacerHeight = $state(0);
	let chatInput = $state<{ focus: () => void } | null>(null);
	let subscription: ISubscription<string> | null = null;
	let mountedChatId: string | undefined;
	let searchingQuery = $state<string | null>(null);
	const attachmentsMap = new SvelteMap<string, ResolvedSource>();
	let activeAttachments = $state<{ id: string; name: string }[]>([]);
	let attachmentsLoaded: Promise<void> = Promise.resolve();

	const itemGap = 16; // gap-4
	const topPadding = 24;
	const bottomPadding = 0;

	function updateSpacer() {
		if (!scrollContainerRef || !userMessageRef) {
			spacerHeight = 0;
			return;
		}

		const userEls = scrollContainerRef.querySelectorAll<HTMLElement>('[data-role="user"]');
		const lastUser = userEls[userEls.length - 1];

		if (!lastUser) {
			spacerHeight = 0;
			return;
		}

		const assistantEls =
			scrollContainerRef.querySelectorAll<HTMLElement>('[data-role="assistant"]');
		const lastAssistant = assistantEls[assistantEls.length - 1];

		const containerH = scrollContainerRef.clientHeight;
		const userH = lastUser.offsetHeight;
		const assistantH = lastAssistant?.offsetHeight ?? 0;
		spacerHeight = Math.max(
			0,
			containerH - topPadding - bottomPadding - userH - itemGap * 2 - assistantH
		);
	}

	function scrollToLastUserMessage() {
		if (!userMessageRef || !scrollContainerRef) return;
		const rect = userMessageRef.getBoundingClientRect();
		const containerRect = scrollContainerRef.getBoundingClientRect();
		scrollContainerRef.scrollTo({
			top: scrollContainerRef.scrollTop + rect.top - containerRect.top - topPadding + itemGap,
			behavior: 'smooth'
		});
	}

	let spacerUpdateScheduled = false;

	function scheduleSpacerUpdate() {
		if (spacerUpdateScheduled) return;

		spacerUpdateScheduled = true;
		tick().then(() => {
			requestAnimationFrame(() => {
				spacerUpdateScheduled = false;
				updateSpacer();
			});
		});
	}

	$effect(() => {
		void messages;
		scheduleSpacerUpdate();
	});

	// Show scroll button trigger
	$effect(() => {
		if (!scrollContainerRef) return;
		const onScroll = () => {
			const { scrollTop, scrollHeight, clientHeight } = scrollContainerRef!;
			showScrollButton = scrollHeight - scrollTop - clientHeight > 100;
		};
		scrollContainerRef.addEventListener('scroll', onScroll);
		return () => scrollContainerRef!.removeEventListener('scroll', onScroll);
	});

	// Load older messages sentinel trigger
	$effect(() => {
		if (!topSentinel || !scrollContainerRef) return;

		const observer = new IntersectionObserver(
			(entries) => {
				if (entries[0].isIntersecting) loadOlderMessages();
			},
			{ root: scrollContainerRef, rootMargin: '400px 0px 0px 0px' }
		);

		observer.observe(topSentinel);
		return () => observer.disconnect();
	});

	function extractAllUuids(content: string): string[] {
		const uuidRe = /[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}/gi;
		return [...new Set([...content.matchAll(uuidRe)].map((m) => m[0]))];
	}

	function loadAttachments(id: string) {
		attachmentsLoaded = api
			.get<{ id: string; fileName: string; detached: boolean }[]>(`/api/chats/${id}/attachments`)
			.then((result) => {
				attachmentsMap.clear();
				(result ?? []).forEach((a) =>
					attachmentsMap.set(a.id, { id: a.id, name: a.fileName, type: 'attachment' })
				);
				activeAttachments = (result ?? [])
					.filter((a) => !a.detached)
					.map((a) => ({ id: a.id, name: a.fileName }));
			})
			.catch(() => {
				attachmentsMap.clear();
				activeAttachments = [];
			});
	}

	async function removeAttachment(id: string) {
		try {
			await api.delete(`/api/chats/${chatId}/attachments/${id}`);
			activeAttachments = activeAttachments.filter((a) => a.id !== id);
		} catch (e) {
			toast.error(e instanceof Error ? e.message : 'Failed to remove attachment.');
		}
	}

	async function resolveLibraryItems(ids: string[]): Promise<SvelteMap<string, ResolvedSource>> {
		const uncached = ids.filter((id) => !libraryItemCache.has(cacheKey(id)));
		if (uncached.length > 0) {
			const inProject = projectId ? `&projectId=${projectId}` : '';
			const items = await api.post<ResolvedSource[]>(
				`/api/library/items?includeAuthors=true${inProject}`,
				uncached
			);
			(items ?? []).forEach((item) => libraryItemCache.set(cacheKey(item.id), item));
		}

		const map = new SvelteMap<string, ResolvedSource>();
		ids.forEach((id) => {
			const item = libraryItemCache.get(cacheKey(id));
			if (item) map.set(id, item);
		});

		return map;
	}

	const refreshProject = getContext<(() => void) | undefined>('refreshProject');
	const addedToProject = new SvelteSet<string>();
	// Derived, so the dialog gets the same object every render and its effect doesn't reset the folder step
	const projectTarget = $derived(projectId ? { id: projectId, title: 'this project' } : undefined);
	let addTarget = $state<ResolvedSource | null>(null);
	let addDialogOpen = $state(false);

	function openAddToProject(source: ResolvedSource) {
		addTarget = source;
		addDialogOpen = true;
	}

	function onAddedToProject(itemId: string) {
		addedToProject.add(itemId);
		const cached = libraryItemCache.get(cacheKey(itemId));
		if (cached) libraryItemCache.set(cacheKey(itemId), { ...cached, inProject: true });
		refreshProject?.();
	}

	// Per chat view, unlike the library cache: access to a document can change, so reopening a chat looks again
	const documentCache = new SvelteMap<string, ResolvedSource | null>();

	/** Looks up cited project documents: one the user can no longer open stays a plain number badge */
	async function resolveDocuments(ids: string[]): Promise<SvelteMap<string, ResolvedSource>> {
		const uncached = ids.filter((id) => !documentCache.has(id));
		await Promise.all(
			uncached.map((id) =>
				projectDocuments
					.get(id)
					.then((doc) =>
						documentCache.set(id, {
							id,
							name: doc.title,
							type: 'document',
							projectId: doc.projectId
						})
					)
					.catch(() => documentCache.set(id, null))
			)
		);

		const map = new SvelteMap<string, ResolvedSource>();
		for (const id of ids) {
			const doc = documentCache.get(id);
			if (doc) map.set(id, doc);
		}

		return map;
	}

	/** Resolves every id cited in these messages: attachments from the chat, documents and library items from the API */
	async function resolveAll(contents: string[]): Promise<SvelteMap<string, ResolvedSource>> {
		await attachmentsLoaded;
		const allUuids = [...new Set(contents.flatMap(extractAllUuids))];
		const documentIds = new Set(contents.flatMap(extractDocumentIds));

		const [library, documents] = await Promise.all([
			resolveLibraryItems(allUuids.filter((u) => !attachmentsMap.has(u) && !documentIds.has(u))),
			resolveDocuments([...documentIds])
		]);

		const lookup = new SvelteMap<string, ResolvedSource>();
		for (const uuid of allUuids) {
			const source = attachmentsMap.get(uuid) ?? documents.get(uuid) ?? library.get(uuid);
			if (source) lookup.set(uuid, source);
		}

		return lookup;
	}

	function sourcesFor(
		content: string,
		lookup: Map<string, ResolvedSource>
	): SvelteMap<string, ResolvedSource> {
		const map = new SvelteMap<string, ResolvedSource>();
		for (const uuid of extractAllUuids(content)) {
			const source = lookup.get(uuid);
			if (source) map.set(uuid, source);
		}

		return map;
	}

	async function fetchSources(content: string, msgId: string) {
		if (extractAllUuids(content).length === 0) return;
		const lookup = await resolveAll([content]);

		messages = messages.map((m) =>
			m.id === msgId ? { ...m, resolvedSources: sourcesFor(content, lookup) } : m
		);
	}

	async function fetchSourcesForMessages(msgs: Message[]) {
		const assistantMsgs = msgs.filter((m) => m.messageRole === 'Assistant');
		if (!assistantMsgs.some((m) => extractAllUuids(m.content).length > 0)) return;
		const lookup = await resolveAll(assistantMsgs.map((m) => m.content));

		messages = msgs.map((m) =>
			m.messageRole === 'Assistant' ? { ...m, resolvedSources: sourcesFor(m.content, lookup) } : m
		);
	}

	function fetchMessages(id: string) {
		api
			.get<{ items: Message[]; hasMore: boolean }>(`/api/chats/${id}/messages`)
			.then((result) => {
				messages = result?.items ?? [];
				hasMoreMessages = result?.hasMore ?? false;
				fetchSourcesForMessages(messages);
				tick().then(() => {
					setTimeout(
						() => (userMessageRef ? scrollToLastUserMessage() : bottomRef?.scrollIntoView()),
						100
					);
				});
			})
			.catch(() => {
				messages = [{ id: 'error', messageRole: 'Assistant', content: 'Failed to load messages.' }];
			});
	}

	async function loadOlderMessages() {
		if (loadingOlder || !hasMoreMessages || messages.length === 0) return;
		loadingOlder = true;

		const oldestCreatedOn = messages[0]?.createdOn;
		const container = scrollContainerRef;
		const prevScrollHeight = container?.scrollHeight ?? 0;

		try {
			const result = await api.get<{ items: Message[]; hasMore: boolean }>(
				`/api/chats/${chatId}/messages?before=${encodeURIComponent(oldestCreatedOn ?? '')}&limit=50`
			);
			messages = [...(result?.items ?? []), ...messages];
			hasMoreMessages = result?.hasMore ?? false;
			loadingOlder = false;

			await tick();
			await new Promise(requestAnimationFrame);
			if (container) {
				const newScrollHeight = container.scrollHeight;
				const delta = newScrollHeight - prevScrollHeight;
				container.scrollTop += delta;
			}

			fetchSourcesForMessages(messages);
		} catch {
			loadingOlder = false;
		}
	}

	function stream(message: string, attachmentIds: string[] = []) {
		if (!hub.connection) return;
		loading = true;

		messages = messages.filter((m) => !(m.messageRole === 'Assistant' && m.content === ''));

		const userId = `${Date.now()}-user`;
		const assistantId = `${Date.now()}-assistant`;
		streamingAssistantId = assistantId;
		messages = [
			...messages,
			{ id: userId, messageRole: 'User', content: message },
			{ id: assistantId, messageRole: 'Assistant', content: '', reasoning: '' }
		];
		tick().then(() => setTimeout(scrollToLastUserMessage, 100));

		subscription = hub.connection
			.stream('StreamChatResponse', message, chatId, attachmentIds, includeLibrary)
			.subscribe({
				next: (chunk) => {
					messages = messages.map((m) =>
						m.id === assistantId ? { ...m, content: m.content + chunk } : m
					);
				},
				error: () => {
					streamingAssistantId = null;
					loading = false;
					thinking = false;
					messages = messages.map((m) =>
						m.id === assistantId ? { ...m, content: 'Something went wrong, please try again.' } : m
					);
					searchingQuery = null;
				},
				complete: () => {
					streamingAssistantId = null;
					loading = false;
					thinking = false;
					searchingQuery = null;

					if (attachmentIds.length > 0) loadAttachments(chatId);

					const content = messages.find((m) => m.id === assistantId)?.content ?? '';
					fetchSources(content, assistantId);

					tick().then(() => chatInput?.focus());
				}
			});
	}

	function stop() {
		subscription?.dispose();
		subscription = null;
		loading = false;
	}

	function handleSend(message: string, attachments: PendingAttachment[]) {
		const attachmentIds = attachments
			.map((a) => a.attachedId)
			.filter((id): id is string => id !== null);
		stream(message, attachmentIds);
	}

	onMount(() => {
		mountedChatId = chatId;
		loadAttachments(chatId);

		if (initialMessage) {
			// Show the message and a loading indicator immediately so the page doesn't
			// render blank (looking like a fresh, empty chat) while we check whether this
			// conversation already has messages.
			loading = true;
			messages = [
				{ id: 'optimistic-user', messageRole: 'User', content: initialMessage },
				{ id: 'optimistic-assistant', messageRole: 'Assistant', content: '' }
			];
			tick().then(() => setTimeout(scrollToLastUserMessage, 100));

			api
				.get<{ items: Message[]; hasMore: boolean }>(`/api/chats/${chatId}/messages`)
				.then((result) => {
					const existing = result?.items ?? [];
					if (existing.length === 0) {
						messages = [];
						stream(initialMessage!, initialAttachmentIds);
					} else {
						loading = false;
						messages = existing;
						hasMoreMessages = result?.hasMore ?? false;
						fetchSourcesForMessages(messages);
						tick().then(() =>
							setTimeout(
								() => (userMessageRef ? scrollToLastUserMessage() : bottomRef?.scrollIntoView()),
								100
							)
						);
					}
				})
				.catch(() => {
					messages = [];
					stream(initialMessage!, initialAttachmentIds);
				});
		} else {
			fetchMessages(chatId);
		}

		return () => {
			subscription?.dispose();
		};
	});

	// Reset variables on chat switch
	$effect(() => {
		const id = chatId;
		if (id === mountedChatId) return; // skip initial run, onMount handled it
		mountedChatId = id;

		messages = [];
		hasMoreMessages = true;
		loadingOlder = false;
		subscription?.dispose();
		subscription = null;
		loading = false;
		loadAttachments(id);
		fetchMessages(id);
	});

	onHubEvent(hub, 'ChatToolStatus', (_tool, label) => {
		searchingQuery = label;
		thinking = false;
	});

	onHubEvent(hub, 'ChatThinking', () => {
		searchingQuery = null;
		thinking = true;
		reasoningRoundStart = true;
	});

	onHubEvent(hub, 'ChatReasoningChunk', (text) => {
		if (!streamingAssistantId) return;

		// Only separate tool rounds that actually produce reasoning, so empty rounds don't stack newlines
		if (reasoningRoundStart && !text.trim()) return;

		const separator = reasoningRoundStart ? '\n\n' : '';
		reasoningRoundStart = false;

		const id = streamingAssistantId;
		messages = messages.map((m) =>
			m.id === id ? { ...m, reasoning: m.reasoning ? m.reasoning + separator + text : text } : m
		);
	});

	const maxLibraryHints = 5;

	onHubEvent(hub, 'ChatLibraryHint', (projectHadHits, items) => {
		if (!streamingAssistantId) return;

		// One answer can search several times: the project had hits if any search found some
		const id = streamingAssistantId;
		messages = messages.map((m) => {
			if (m.id !== id) return m;
			const known = m.libraryHint?.items ?? [];
			const added = items.filter((i) => !known.some((k) => k.id === i.id));

			return {
				...m,
				libraryHint: {
					projectHadHits: (m.libraryHint?.projectHadHits ?? false) || projectHadHits,
					items: [...known, ...added].slice(0, maxLibraryHints)
				}
			};
		});
	});

	function searchLibraryToo(question: string) {
		includeLibrary = true;
		stream(question);
	}
</script>

<div class="flex h-full flex-col">
	<div bind:this={scrollContainerRef} class="chat-scroll-container flex-1 overflow-y-auto pt-6">
		<div class="mx-auto flex w-full max-w-2xl flex-col gap-4 px-4">
			<div bind:this={topSentinel}></div>

			<div
				class="flex justify-center py-2 text-xs text-muted-foreground"
				class:invisible={!loadingOlder}
			>
				<span class="status-spinner"></span>
			</div>

			{#each messages as msg, i (msg.id)}
				{#if msg.messageRole === 'User'}
					<div
						bind:this={userMessageRef}
						data-role="user"
						class="max-w-[80%] self-end rounded-2xl bg-accent px-4 py-2 text-sm"
					>
						{msg.content}
					</div>
				{:else}
					<div class="flex flex-col gap-1">
						{#if msg.content === '' && loading}
							<div
								bind:this={assistantMessageRef}
								data-role="assistant"
								class="flex items-center gap-1 text-xs text-muted-foreground"
							>
								{#if searchingQuery}
									<span class="status-spinner"></span>{searchingQuery}
								{:else if thinking}
									<span class="status-spinner"></span>Thinking...
								{:else}
									<span class="thinking-dot"></span>
									<span class="thinking-dot" style="animation-delay: 0.15s"></span>
									<span class="thinking-dot" style="animation-delay: 0.3s"></span>
								{/if}
							</div>
						{/if}

						{#if msg.reasoning}
							<details class="chat-thinking-block" open={msg.content === ''}>
								<summary class="chat-thinking-summary">
									{msg.content === '' ? 'Thinking...' : 'View reasoning'}
								</summary>
								<div class="chat-thinking-content">{msg.reasoning}</div>
							</details>
						{/if}

						{#if msg.content !== ''}
							<div
								bind:this={assistantMessageRef}
								data-role="assistant"
								class="prose prose-sm max-w-none text-sm"
							>
								<ChatMessage
									content={msg.content}
									resolvedSources={msg.resolvedSources}
									{render}
									onAddToProject={projectId ? openAddToProject : undefined}
									{addedToProject}
								/>
							</div>
						{/if}

						{#if msg.libraryHint && msg.content !== '' && !includeLibrary && !(loading && i === messages.length - 1) && (!msg.libraryHint.projectHadHits || msg.libraryHint.items.length > 0)}
							{@const question =
								messages[i - 1]?.messageRole == 'User' ? messages[i - 1].content : null}
							<LibraryHint
								projectHadHits={msg.libraryHint.projectHadHits}
								items={msg.libraryHint.items}
								disabled={loading}
								onSearch={question ? () => searchLibraryToo(question) : undefined}
							/>
						{/if}
					</div>
				{/if}
			{/each}

			<div style="height: {spacerHeight}px"></div>
			<div bind:this={bottomRef}></div>
		</div>
	</div>

	<div class="relative shrink-0 pb-4">
		{#if showScrollButton}
			<div class="absolute -top-12 left-1/2 -translate-x-1/2" transition:fade={{ duration: 150 }}>
				<button
					onclick={() => bottomRef?.scrollIntoView({ behavior: 'smooth' })}
					class="flex cursor-pointer items-center gap-1.5 rounded-full border bg-background px-3 py-1.5 text-xs text-muted-foreground shadow-sm transition-colors hover:text-foreground"
				>
					<ArrowDown size={12} />
					Scroll to bottom
				</button>
			</div>
		{/if}
		<div class="mx-auto max-w-2xl px-4">
			<ChatInput
				bind:this={chatInput}
				{chatId}
				{loading}
				{activeAttachments}
				showLibraryToggle={!!projectId}
				bind:includeLibrary
				onRemoveAttachment={removeAttachment}
				onSend={handleSend}
				onStop={stop}
			/>
			<p class="mt-2 text-center text-xs text-muted-foreground">
				AI can make mistakes. Verify important information.
			</p>
		</div>
	</div>
</div>

{#if projectTarget}
	<AddToProjectDialog
		bind:open={addDialogOpen}
		item={addTarget}
		project={projectTarget}
		onadded={onAddedToProject}
	/>
{/if}

<style>
	:global(.chat-cite-num) {
		display: inline-flex;
		align-items: center;
		justify-content: center;
		font-size: 0.65rem;
		font-weight: 600;
		line-height: 1;
		min-width: 1.1rem;
		height: 1.1rem;
		padding: 0 0.25rem;
		border-radius: 9999px;
		background-color: color-mix(in oklch, var(--primary) 15%, transparent);
		color: var(--primary);
		text-decoration: none;
		vertical-align: super;
		margin: 0 1px;
		cursor: pointer;
	}
	:global(.chat-cite-num:hover) {
		background-color: color-mix(in oklch, var(--primary) 25%, transparent);
	}
	:global(.chat-cite-source) {
		display: inline-block;
		max-width: 100%;
		overflow: hidden;
		text-overflow: ellipsis;
		white-space: nowrap;
		vertical-align: bottom;
		color: var(--muted-foreground);
		font-size: 0.8rem;
		text-decoration: underline;
		text-underline-offset: 3px;
		text-decoration-color: color-mix(in oklch, var(--muted-foreground) 40%, transparent);
		transition: color 0.15s;
	}
	:global(.chat-cite-source:hover) {
		color: var(--foreground);
	}
	/* render() writes the closing mark itself, before the citations; no-close-quote still ends the quote level */
	:global(.prose blockquote p.quote-cited::after) {
		content: no-close-quote;
	}
	:global(.quote-close) {
		margin-right: 0.2rem;
	}
	:global(.chat-cite-source-tag) {
		display: inline-block;
		margin-left: 0.4rem;
		padding: 0.05rem 0.35rem;
		border-radius: 9999px;
		background-color: color-mix(in oklch, var(--muted-foreground) 15%, transparent);
		font-size: 0.62rem;
		font-weight: 600;
		text-transform: uppercase;
		letter-spacing: 0.03em;
		text-decoration: none;
		vertical-align: middle;
	}
	:global(.status-spinner) {
		display: inline-block;
		width: 0.7rem;
		height: 0.7rem;
		border-radius: 9999px;
		border: 1.5px solid var(--muted-foreground);
		border-top-color: transparent;
		animation: spin 0.6s linear infinite;
		margin-right: 0.4rem;
		flex-shrink: 0;
	}
	@keyframes spin {
		to {
			transform: rotate(360deg);
		}
	}
	:global(.thinking-dot) {
		display: inline-block;
		width: 0.4rem;
		height: 0.4rem;
		border-radius: 9999px;
		background-color: var(--muted-foreground);
		animation: thinking-bounce 0.8s ease-in-out infinite;
	}
	@keyframes thinking-bounce {
		0%,
		80%,
		100% {
			transform: translateY(0);
			opacity: 0.4;
		}
		40% {
			transform: translateY(-0.3rem);
			opacity: 1;
		}
	}
	:global(.chat-link) {
		color: var(--primary);
		text-decoration: underline;
		text-underline-offset: 3px;
	}
	:global(.ai-knowledge-block) {
		border-left: 2px solid oklch(0.75 0.12 85);
		padding-left: 0.75rem;
		margin: 0.5rem 0;
		opacity: 0.85;
	}
	:global(.ai-badge) {
		display: inline-flex;
		align-items: center;
		justify-content: center;
		font-size: 0.7rem;
		font-weight: 700;
		line-height: 1;
		padding: 0.2rem 0.5rem;
		border-radius: 9999px;
		background-color: color-mix(in oklch, oklch(0.8 0.15 85) 20%, transparent);
		color: oklch(0.55 0.15 85);
		vertical-align: middle;
		margin-right: 0.2rem;
		cursor: default;
	}

	.chat-thinking-block {
		opacity: 0.75;
		font-size: 0.8rem;
	}

	.chat-thinking-summary {
		cursor: pointer;
		color: var(--muted-foreground);
		font-weight: 500;
		user-select: none;
	}

	.chat-thinking-content {
		white-space: pre-wrap;
		color: var(--muted-foreground);
		margin-top: 0.35rem;
		border-left: 2px solid var(--muted-foreground);
		padding-left: 0.75rem;
	}

	.chat-scroll-container {
		overflow-anchor: none;
	}
</style>
