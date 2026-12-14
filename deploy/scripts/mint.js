const { ethers } = require("hardhat");

/**
 * Calls mintWithProof() on the vBTCb proxy with signatures you already have.
 *
 * Usage (Windows cmd):
 *   set DEPLOYER_PRIVATE_KEY=0xYourBasePrivateKey   any funded account; it gets no rights
 *   set PROXY_ADDRESS=0xYourProxyAddress
 *   set MINT_TO=0xYourBaseAddress
 *   set MINT_AMOUNT=100000
 *   set MINT_LOCK_ID=yourLockId
 *   set MINT_NONCE=12345
 *   set MINT_SIGS=0xsig1,0xsig2
 *   V6 proxies (MESSAGE_VERSION 6) also need the VFX block the signers signed at:
 *   set MINT_VFX_HEIGHT=123456
 *   set MINT_VFX_BLOCK_HASH=0x...                    32 bytes
 *   npx hardhat run scripts/mint.js --network baseSepolia
 *
 * On V6 the signatures are sent in ascending order of their signers' addresses, as the contract counts them.
 */
const MINT_TYPES = {
    Mint: [
        { name: "to", type: "address" },
        { name: "amount", type: "uint256" },
        { name: "lockId", type: "string" },
        { name: "nonce", type: "uint256" },
        { name: "vfxHeight", type: "uint256" },
        { name: "vfxBlockHash", type: "bytes32" },
    ],
};

async function main() {
    const { PROXY_ADDRESS: proxyAddress, MINT_TO: mintTo, MINT_AMOUNT: mintAmount, MINT_LOCK_ID: mintLockId, MINT_NONCE: mintNonce, MINT_SIGS: mintSigs } = process.env;
    if (!proxyAddress || !mintTo || !mintAmount || !mintLockId || !mintNonce || !mintSigs) {
        console.log("Missing environment variables. Required:");
        console.log("  PROXY_ADDRESS  - vBTCb proxy contract address");
        console.log("  MINT_TO        - Recipient Base address");
        console.log("  MINT_AMOUNT    - Amount in satoshis (e.g. 100000 = 0.001 BTC)");
        console.log("  MINT_LOCK_ID   - Lock ID from VFX bridge lock");
        console.log("  MINT_NONCE     - The mint's nonce, as signed");
        console.log("  MINT_SIGS      - Comma-separated validator signatures");
        console.log("  V6 only: MINT_VFX_HEIGHT and MINT_VFX_BLOCK_HASH, the VFX block the signers signed at");
        process.exit(1);
    }

    const [signer] = await ethers.getSigners();
    let signatures = mintSigs.split(",").map((s) => s.trim()).filter((s) => s.length > 0);
    const versionReader = new ethers.Contract(proxyAddress, ["function MESSAGE_VERSION() view returns (uint256)"], signer);
    let version = 3;
    try { version = Number(await versionReader.MESSAGE_VERSION()); } catch { /* V3 has no MESSAGE_VERSION */ }

    console.log("=== mintWithProof ===");
    console.log("Contract:", proxyAddress, `(message version ${version})`);
    console.log("To:", mintTo);
    console.log("Amount:", mintAmount, "satoshis");
    console.log("Lock ID:", mintLockId);
    console.log("Nonce:", mintNonce);

    let tx;
    if (version >= 6) {
        const vfxHeight = process.env.MINT_VFX_HEIGHT;
        const vfxBlockHash = process.env.MINT_VFX_BLOCK_HASH;
        if (!vfxHeight || !vfxBlockHash) {
            console.error("ERROR: a V6 proxy needs MINT_VFX_HEIGHT and MINT_VFX_BLOCK_HASH, the VFX block the signers signed at.");
            process.exit(1);
        }
        const { chainId } = await ethers.provider.getNetwork();
        const domain = { name: "vBTCb", version: "6", chainId, verifyingContract: proxyAddress };
        const value = { to: mintTo, amount: BigInt(mintAmount), lockId: mintLockId, nonce: BigInt(mintNonce), vfxHeight: BigInt(vfxHeight), vfxBlockHash };
        // The contract counts a signature only when its signer is above the last one counted.
        const signerOf = new Map(signatures.map((sig) => [sig, ethers.verifyTypedData(domain, MINT_TYPES, value, sig)]));
        signatures = [...new Set(signatures)].sort((a, b) => (BigInt(signerOf.get(a)) < BigInt(signerOf.get(b)) ? -1 : 1));
        console.log("VFX block:", vfxHeight, vfxBlockHash);
        console.log("Signers (ascending):");
        signatures.forEach((s) => console.log("  " + signerOf.get(s)));
        const contract = new ethers.Contract(proxyAddress, [
            "function mintWithProof(address to, uint256 amount, string lockId, uint256 nonce, uint256 vfxHeight, bytes32 vfxBlockHash, bytes[] signatures)",
        ], signer);
        console.log("\nSending mint transaction...");
        tx = await contract.mintWithProof(mintTo, BigInt(mintAmount), mintLockId, BigInt(mintNonce), BigInt(vfxHeight), vfxBlockHash, signatures);
    } else {
        console.log("Signatures:", signatures.length);
        const contract = new ethers.Contract(proxyAddress, [
            "function mintWithProof(address to, uint256 amount, string lockId, uint256 nonce, bytes[] signatures)",
        ], signer);
        console.log("\nSending mint transaction...");
        tx = await contract.mintWithProof(mintTo, BigInt(mintAmount), mintLockId, BigInt(mintNonce), signatures);
    }

    console.log("TX hash:", tx.hash);
    console.log("Waiting for confirmation...");
    const receipt = await tx.wait();
    console.log("Confirmed in block:", receipt.blockNumber);

    const reader = new ethers.Contract(proxyAddress, ["function balanceOf(address account) view returns (uint256)"], signer);
    const balance = await reader.balanceOf(mintTo);
    console.log("\nvBTC.b balance:", balance.toString(), "satoshis");
    console.log("vBTC.b balance:", Number(balance) / 1e8, "BTC");
}

main()
    .then(() => process.exit(0))
    .catch((error) => {
        console.error(error);
        process.exit(1);
    });
